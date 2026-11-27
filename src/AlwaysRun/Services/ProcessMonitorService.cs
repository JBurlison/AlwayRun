using System.Collections.Concurrent;
using System.Diagnostics;
using AlwaysRun.Models;
using Microsoft.Extensions.Logging;

namespace AlwaysRun.Services;

/// <summary>
/// Internal state for a monitored application. All mutable members are guarded by
/// <see cref="ProcessMonitorService"/>'s synchronization lock.
/// </summary>
internal sealed class MonitoredAppState
{
    public required ManagedAppConfig Config { get; set; }
    public Process? Process { get; set; }
    public Process? StoppingProcess { get; set; }
    public Process? GracefulCommandProcess { get; set; }
    public AppStatus Status { get; set; } = AppStatus.Stopped;
    public int AttemptCount { get; set; }
    public DateTimeOffset? LastStartTime { get; set; }
    public DateTimeOffset? LastExitTime { get; set; }
    public int? LastExitCode { get; set; }
    public string? LastError { get; set; }
    public CancellationTokenSource? RestartCts;
    public CancellationTokenSource? ScheduledRestartCts;
    public CancellationTokenSource? ActiveScheduledRestartCts;
    public Task? ActiveScheduledRestartTask { get; set; }
    public bool IsRemoved { get; set; }

    /// <summary>
    /// Incremented by every manual stop, pause, or removal. In-flight launches,
    /// queued crash restarts, and scheduled restarts only proceed if this has not changed.
    /// </summary>
    public int StopVersion { get; set; }
}

/// <summary>
/// Manages process monitoring, exit handling, and restart scheduling with exponential backoff.
/// </summary>
public sealed class ProcessMonitorService : IProcessMonitorService, IDisposable
{
    private static readonly TimeSpan DefaultGracefulStopTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan DefaultMinimumScheduledRestartDelay = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan KillWaitTimeout = TimeSpan.FromSeconds(5);

    private readonly IProcessLauncher _processLauncher;
    private readonly IRecoveryLogService _recoveryLog;
    private readonly BackoffPolicy _backoffPolicy;
    private readonly ILogger<ProcessMonitorService> _logger;
    private readonly TimeSpan _gracefulStopTimeout;
    private readonly TimeSpan _minimumScheduledRestartDelay;
    private readonly Func<Process, ILogger, CancellationToken, Task<bool>> _ctrlCSender;

    private readonly ConcurrentDictionary<Guid, MonitoredAppState> _apps = new();

    // Guards all MonitoredAppState mutations, status transitions, CTS ownership, and
    // Process ownership. Never raise StatusChanged or cancel/dispose CTSs while holding it.
    private readonly object _lock = new();
    private readonly CancellationTokenSource _disposeCts = new();
    private bool _disposed;
    private bool _autoRestartPaused;

    public ProcessMonitorService(
        IProcessLauncher processLauncher,
        IRecoveryLogService recoveryLog,
        BackoffPolicy backoffPolicy,
        ILogger<ProcessMonitorService> logger)
        : this(
            processLauncher,
            recoveryLog,
            backoffPolicy,
            logger,
            DefaultGracefulStopTimeout,
            DefaultMinimumScheduledRestartDelay,
            ConsoleControlService.SendCtrlCThenYAsync)
    {
    }

    internal ProcessMonitorService(
        IProcessLauncher processLauncher,
        IRecoveryLogService recoveryLog,
        BackoffPolicy backoffPolicy,
        ILogger<ProcessMonitorService> logger,
        TimeSpan gracefulStopTimeout,
        TimeSpan minimumScheduledRestartDelay,
        Func<Process, ILogger, CancellationToken, Task<bool>> ctrlCSender)
    {
        _processLauncher = processLauncher;
        _recoveryLog = recoveryLog;
        _backoffPolicy = backoffPolicy;
        _logger = logger;
        _gracefulStopTimeout = gracefulStopTimeout;
        _minimumScheduledRestartDelay = minimumScheduledRestartDelay;
        _ctrlCSender = ctrlCSender;
    }

    /// <inheritdoc/>
    public event EventHandler<AppStatusChangedEventArgs>? StatusChanged;

    /// <inheritdoc/>
    public Task InitializeAsync(IEnumerable<ManagedAppConfig> apps, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        lock (_lock)
        {
            if (_disposed)
            {
                return Task.CompletedTask;
            }

            foreach (var app in apps)
            {
                var state = new MonitoredAppState
                {
                    Config = app,
                    Status = app.IsPaused ? AppStatus.Paused : AppStatus.Stopped,
                    LastStartTime = app.LastStartTime,
                    LastExitTime = app.LastExitTime,
                    LastExitCode = app.LastExitCode
                };
                _apps[app.Id] = state;
                _logger.LogDebug("Initialized monitoring for {DisplayName} ({AppId}), IsPaused={IsPaused}",
                    app.DisplayName, app.Id, app.IsPaused);
            }
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public Task UpdateAppAsync(ManagedAppConfig app, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        CancellationTokenSource? oldPeriodicCts = null;
        PeriodicRestartSchedule? periodicSchedule = null;

        lock (_lock)
        {
            if (_disposed)
            {
                return Task.CompletedTask;
            }

            if (_apps.TryGetValue(app.Id, out var state))
            {
                state.Config = app;
                if (state.Status == AppStatus.Running)
                {
                    periodicSchedule = TryCreatePeriodicScheduleLocked(
                        state, fullIntervalFromNow: false, out oldPeriodicCts);
                }
                else
                {
                    oldPeriodicCts = Detach(ref state.ScheduledRestartCts);
                }
                _logger.LogInformation("Updated configuration for {DisplayName} ({AppId})", app.DisplayName, app.Id);
            }
            else
            {
                var newState = new MonitoredAppState
                {
                    Config = app,
                    Status = app.IsPaused ? AppStatus.Paused : AppStatus.Stopped
                };
                _apps[app.Id] = newState;
                _logger.LogInformation("Added new app for monitoring: {DisplayName} ({AppId})", app.DisplayName, app.Id);
            }
        }

        CancelAndDispose(oldPeriodicCts);
        if (periodicSchedule is not null)
        {
            StartPeriodicRestartTask(periodicSchedule);
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public async Task RemoveAppAsync(Guid appId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        MonitoredAppState? state;
        lock (_lock)
        {
            if (!_apps.TryRemove(appId, out state))
            {
                return;
            }

            state.IsRemoved = true;
            _logger.LogInformation("Removing app from monitoring: {DisplayName} ({AppId})",
                state.Config.DisplayName, appId);
        }

        await StopInternalAsync(state, setPausedStatus: false, ct);
    }

    /// <inheritdoc/>
    public async Task StartAllAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        _logger.LogInformation("Starting all non-paused applications");

        List<MonitoredAppState> candidates;
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            candidates = _apps.Values
                .Where(s => !s.IsRemoved && !s.Config.IsPaused &&
                            s.Status is not (AppStatus.Running or AppStatus.Starting or AppStatus.Paused))
                .ToList();
        }

        var tasks = candidates
            .Select(s => StartInternalAsync(s, resetBackoff: true, expectedStopVersion: null, isAutomatic: false, ct))
            .ToList();

        await Task.WhenAll(tasks);
    }

    /// <inheritdoc/>
    public async Task StopAllAsync(CancellationToken ct = default)
    {
        _logger.LogInformation("Stopping all running applications");

        // Include apps that are not running: an app waiting out its restart backoff
        // (Stopped or Error) or mid-scheduled-restart still has pending work to cancel.
        List<MonitoredAppState> states;
        lock (_lock)
        {
            states = _apps.Values.ToList();
        }

        var tasks = states
            .Select(s => StopInternalAsync(s, setPausedStatus: false, ct))
            .ToList();

        await Task.WhenAll(tasks);
    }

    /// <inheritdoc/>
    public async Task SetAutoRestartPausedAsync(bool paused, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        var ctsToCancel = new List<CancellationTokenSource>();
        var periodicToStart = new List<PeriodicRestartSchedule>();

        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _autoRestartPaused = paused;
            _logger.LogInformation("Automatic restarts {State}", paused ? "paused" : "resumed");

            if (paused)
            {
                foreach (var state in _apps.Values)
                {
                    if (Detach(ref state.RestartCts) is { } restartCts)
                    {
                        ctsToCancel.Add(restartCts);
                    }

                    if (Detach(ref state.ScheduledRestartCts) is { } scheduledCts)
                    {
                        ctsToCancel.Add(scheduledCts);
                    }
                }
            }
            else
            {
                foreach (var state in _apps.Values)
                {
                    if (state.Status == AppStatus.Running && !state.IsRemoved)
                    {
                        var schedule = TryCreatePeriodicScheduleLocked(
                            state, fullIntervalFromNow: false, out var oldCts);
                        if (oldCts is not null)
                        {
                            ctsToCancel.Add(oldCts);
                        }
                        if (schedule is not null)
                        {
                            periodicToStart.Add(schedule);
                        }
                    }
                }
            }
        }

        foreach (var cts in ctsToCancel)
        {
            CancelAndDispose(cts);
        }

        if (paused)
        {
            return;
        }

        foreach (var schedule in periodicToStart)
        {
            StartPeriodicRestartTask(schedule);
        }

        await StartAllAsync(ct);
    }

    /// <inheritdoc/>
    public Task StartAsync(Guid appId, CancellationToken ct = default)
    {
        if (!_apps.TryGetValue(appId, out var state))
        {
            _logger.LogWarning("Cannot start unknown app {AppId}", appId);
            return Task.CompletedTask;
        }

        return StartInternalAsync(state, resetBackoff: true, expectedStopVersion: null, isAutomatic: false, ct);
    }

    /// <inheritdoc/>
    public Task StopAsync(Guid appId, CancellationToken ct = default)
    {
        if (!_apps.TryGetValue(appId, out var state))
        {
            _logger.LogWarning("Cannot stop unknown app {AppId}", appId);
            return Task.CompletedTask;
        }

        return StopInternalAsync(state, setPausedStatus: false, ct);
    }

    /// <inheritdoc/>
    public async Task PauseAsync(Guid appId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        if (!_apps.TryGetValue(appId, out var state))
        {
            _logger.LogWarning("Cannot pause unknown app {AppId}", appId);
            return;
        }

        string displayName;
        lock (_lock)
        {
            if (_disposed || state.IsRemoved)
            {
                return;
            }
            displayName = state.Config.DisplayName;
        }

        _logger.LogInformation("Pausing monitoring for {DisplayName} ({AppId})", displayName, appId);

        await StopInternalAsync(state, setPausedStatus: true, ct);

        _ = _recoveryLog.LogEventAsync(appId, new RecoveryEvent
        {
            Timestamp = _backoffPolicy.TimeProvider.GetUtcNow(),
            EventType = RecoveryEventType.Paused
        });
    }

    /// <inheritdoc/>
    public Task ResumeAsync(Guid appId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        if (!_apps.TryGetValue(appId, out var state))
        {
            _logger.LogWarning("Cannot resume unknown app {AppId}", appId);
            return Task.CompletedTask;
        }

        lock (_lock)
        {
            if (_disposed || state.IsRemoved)
            {
                return Task.CompletedTask;
            }

            if (state.Status != AppStatus.Paused && !state.Config.IsPaused)
            {
                _logger.LogDebug("App {DisplayName} ({AppId}) is not paused, status={Status}",
                    state.Config.DisplayName, appId, state.Status);
                return Task.CompletedTask;
            }

            _logger.LogInformation("Resuming monitoring for {DisplayName} ({AppId})", state.Config.DisplayName, appId);
            state.Config = state.Config with { IsPaused = false };
            state.Status = AppStatus.Stopped;
            state.AttemptCount = 0; // Reset backoff on manual resume
        }

        _ = _recoveryLog.LogEventAsync(appId, new RecoveryEvent
        {
            Timestamp = _backoffPolicy.TimeProvider.GetUtcNow(),
            EventType = RecoveryEventType.Resumed
        });

        return StartInternalAsync(state, resetBackoff: true, expectedStopVersion: null, isAutomatic: false, ct);
    }

    /// <inheritdoc/>
    public AppStatus GetStatus(Guid appId)
    {
        lock (_lock)
        {
            return _apps.TryGetValue(appId, out var state) ? state.Status : AppStatus.Stopped;
        }
    }

    private async Task StartInternalAsync(
        MonitoredAppState state,
        bool resetBackoff,
        int? expectedStopVersion,
        bool isAutomatic,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        int stopVersion;
        int attemptSnapshot;
        ManagedAppConfig configSnapshot;
        AppStatusChangedEventArgs startingSnapshot;
        CancellationTokenSource? oldRestartCts;

        lock (_lock)
        {
            if (_disposed || state.IsRemoved ||
                state.Status is AppStatus.Running or AppStatus.Starting or AppStatus.Paused ||
                state.Config.IsPaused)
            {
                return;
            }

            if (isAutomatic && _autoRestartPaused)
            {
                return;
            }

            if (expectedStopVersion.HasValue && state.StopVersion != expectedStopVersion.Value)
            {
                return;
            }

            oldRestartCts = Detach(ref state.RestartCts);
            if (resetBackoff)
            {
                state.AttemptCount = 0;
            }

            state.Status = AppStatus.Starting;
            state.LastError = null;
            stopVersion = state.StopVersion;
            attemptSnapshot = state.AttemptCount;
            configSnapshot = state.Config;
            startingSnapshot = SnapshotStatusLocked(state);
        }

        CancelAndDispose(oldRestartCts);
        RaiseStatusChanged(startingSnapshot);

        _logger.LogInformation("Starting {DisplayName} ({AppId}), attempt {Attempt}",
            configSnapshot.DisplayName, configSnapshot.Id, attemptSnapshot);

        // Run process creation on the thread pool so File.Exists, Process.Start, and
        // ConsoleControlService.EnterProcessCreation never block the WPF UI thread.
        var result = await Task.Run(() => _processLauncher.Start(configSnapshot), CancellationToken.None);

        if (!result.IsSuccess || result.Value is null)
        {
            _logger.LogError("Failed to start {DisplayName} ({AppId}): {Error}",
                configSnapshot.DisplayName, configSnapshot.Id, result.Error);

            AppStatusChangedEventArgs? errorSnapshot = null;
            RestartSchedule? restartSchedule = null;
            CancellationTokenSource? replacedRestartCts = null;

            lock (_lock)
            {
                if (WasStoppedSinceLocked(state, stopVersion) ||
                    state.Config.IsPaused || state.Status == AppStatus.Paused)
                {
                    return;
                }

                state.Status = AppStatus.Error;
                state.LastError = result.Error;
                errorSnapshot = SnapshotStatusLocked(state);
                restartSchedule = TryCreateRestartScheduleLocked(state, stopVersion, out replacedRestartCts);
            }

            CancelAndDispose(replacedRestartCts);
            RaiseStatusChanged(errorSnapshot);

            _ = _recoveryLog.LogEventAsync(configSnapshot.Id, new RecoveryEvent
            {
                Timestamp = _backoffPolicy.TimeProvider.GetUtcNow(),
                EventType = RecoveryEventType.RestartFailed,
                AttemptNumber = attemptSnapshot,
                Error = result.Error
            });

            if (restartSchedule is not null)
            {
                StartRestartTask(restartSchedule);
            }

            return;
        }

        var process = result.Value;
        bool stoppedWhileLaunching;
        AppStatusChangedEventArgs? statusSnapshot = null;
        PeriodicRestartSchedule? periodicSchedule = null;
        CancellationTokenSource? oldPeriodicCts = null;

        lock (_lock)
        {
            stoppedWhileLaunching = ct.IsCancellationRequested ||
                                    WasStoppedSinceLocked(state, stopVersion) ||
                                    state.Config.IsPaused ||
                                    state.Status == AppStatus.Paused;

            if (!stoppedWhileLaunching)
            {
                state.Process = process;
                state.Status = AppStatus.Running;
                state.LastStartTime = _backoffPolicy.TimeProvider.GetUtcNow();
                state.LastError = null;
                statusSnapshot = SnapshotStatusLocked(state);
                periodicSchedule = TryCreatePeriodicScheduleLocked(
                    state, fullIntervalFromNow: false, out oldPeriodicCts);
            }
            else if (ct.IsCancellationRequested && !WasStoppedSinceLocked(state, stopVersion) &&
                     state.Status == AppStatus.Starting)
            {
                state.Status = AppStatus.Stopped;
                statusSnapshot = SnapshotStatusLocked(state);
            }
        }

        if (stoppedWhileLaunching)
        {
            _logger.LogInformation("{DisplayName} ({AppId}) was stopped while starting; ending the new process",
                configSnapshot.DisplayName, configSnapshot.Id);
            TryKillProcessTree(process, configSnapshot.DisplayName);
            process.Dispose();

            if (statusSnapshot is not null)
            {
                RaiseStatusChanged(statusSnapshot);
            }

            ct.ThrowIfCancellationRequested();
            return;
        }

        CancelAndDispose(oldPeriodicCts);

        // Attach the exit handler right away. Exited is raised only once, so an
        // exit that happened before this line is handled by the HasExited check below.
        process.Exited += (_, _) => OnProcessExited(state, process);

        if (statusSnapshot is not null)
        {
            RaiseStatusChanged(statusSnapshot);
        }

        var eventType = attemptSnapshot > 0 ? RecoveryEventType.Restarted : RecoveryEventType.Started;
        _ = _recoveryLog.LogEventAsync(configSnapshot.Id, new RecoveryEvent
        {
            Timestamp = _backoffPolicy.TimeProvider.GetUtcNow(),
            EventType = eventType,
            AttemptNumber = attemptSnapshot
        });

        if (periodicSchedule is not null)
        {
            StartPeriodicRestartTask(periodicSchedule);
        }

        if (HasExited(process))
        {
            OnProcessExited(state, process);
        }
    }

    private void OnProcessExited(MonitoredAppState state, Process exitedProcess)
    {
        ManagedAppConfig configSnapshot;
        DateTimeOffset? lastStartTime;
        int stopVersion;
        CancellationTokenSource? oldPeriodicCts;

        try
        {
            // Handle each exit once. Stop, pause, removal, and scheduled restarts detach
            // state.Process before ending it, so a late callback for that process (or
            // a second notification for this one) does nothing.
            lock (_lock)
            {
                if (!ReferenceEquals(state.Process, exitedProcess) || state.IsRemoved)
                {
                    return;
                }

                state.Process = null;
                oldPeriodicCts = Detach(ref state.ScheduledRestartCts);
                stopVersion = state.StopVersion;
                configSnapshot = state.Config;
                lastStartTime = state.LastStartTime;
            }

            CancelAndDispose(oldPeriodicCts);

            int? exitCode;
            try
            {
                exitCode = TryGetExitCode(exitedProcess);
            }
            finally
            {
                exitedProcess.Dispose();
            }

            var exitTime = _backoffPolicy.TimeProvider.GetUtcNow();
            var resetBackoff = lastStartTime.HasValue && _backoffPolicy.ShouldResetAttempts(lastStartTime.Value);

            _logger.LogInformation(
                "Process exited for {DisplayName} ({AppId}) with code {ExitCode}",
                configSnapshot.DisplayName, configSnapshot.Id, exitCode);

            AppStatusChangedEventArgs? statusSnapshot = null;
            RestartSchedule? restartSchedule = null;
            CancellationTokenSource? oldRestartCts = null;
            var shouldLogCrash = false;
            var attemptAtCrash = 0;

            lock (_lock)
            {
                state.LastExitTime = exitTime;
                state.LastExitCode = exitCode;

                if (resetBackoff)
                {
                    _logger.LogDebug("Process {DisplayName} ({AppId}) ran healthy, resetting backoff",
                        configSnapshot.DisplayName, configSnapshot.Id);
                    state.AttemptCount = 0;
                }

                if (state.IsRemoved)
                {
                    return;
                }

                if (state.Config.IsPaused || state.Status == AppStatus.Paused)
                {
                    state.Status = AppStatus.Paused;
                    statusSnapshot = SnapshotStatusLocked(state);
                }
                else if (state.StopVersion != stopVersion)
                {
                    // Stopped concurrently while we were reading the exit code.
                    if (state.Process is null && state.Status != AppStatus.Starting)
                    {
                        state.Status = AppStatus.Stopped;
                        statusSnapshot = SnapshotStatusLocked(state);
                    }
                }
                else
                {
                    state.Status = AppStatus.Stopped;
                    attemptAtCrash = state.AttemptCount;
                    shouldLogCrash = true;
                    statusSnapshot = SnapshotStatusLocked(state);
                    restartSchedule = TryCreateRestartScheduleLocked(state, stopVersion, out oldRestartCts);
                }
            }

            CancelAndDispose(oldRestartCts);

            if (statusSnapshot is not null)
            {
                RaiseStatusChanged(statusSnapshot);
            }

            if (shouldLogCrash)
            {
                var uptime = lastStartTime.HasValue
                    ? exitTime - lastStartTime.Value
                    : (TimeSpan?)null;

                _ = _recoveryLog.LogEventAsync(configSnapshot.Id, new RecoveryEvent
                {
                    Timestamp = exitTime,
                    EventType = RecoveryEventType.Crashed,
                    ExitCode = exitCode,
                    Uptime = uptime,
                    AttemptNumber = attemptAtCrash,
                    RestartDelay = restartSchedule?.Delay
                });
            }

            if (restartSchedule is not null)
            {
                StartRestartTask(restartSchedule);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error handling process exit for {AppId}", state.Config.Id);
        }
    }

    private RestartSchedule? TryCreateRestartScheduleLocked(
        MonitoredAppState state,
        int stopVersion,
        out CancellationTokenSource? previousCts)
    {
        previousCts = Detach(ref state.RestartCts);

        if (_disposed || _autoRestartPaused || state.IsRemoved ||
            state.Config.IsPaused || state.Status == AppStatus.Paused ||
            state.StopVersion != stopVersion)
        {
            return null;
        }

        var restartDelaySeconds = Math.Clamp(state.Config.RestartDelaySeconds,
            ManagedAppConfig.MinRestartDelaySeconds, ManagedAppConfig.MaxRestartDelaySeconds);
        var customInitialDelay = TimeSpan.FromSeconds(restartDelaySeconds);
        var delay = _backoffPolicy.GetNextDelay(state.AttemptCount, addJitter: true, customInitialDelay);
        state.AttemptCount++;

        var cts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
        state.RestartCts = cts;

        _logger.LogInformation(
            "Scheduling restart for {DisplayName} ({AppId}) in {Delay:F1}s (attempt {Attempt})",
            state.Config.DisplayName, state.Config.Id, delay.TotalSeconds, state.AttemptCount);

        return new RestartSchedule(state, delay, stopVersion, cts.Token, state.Config.DisplayName, state.Config.Id);
    }

    private void StartRestartTask(RestartSchedule schedule)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(schedule.Delay, schedule.Token);

                if (!schedule.Token.IsCancellationRequested)
                {
                    await StartInternalAsync(
                        schedule.State,
                        resetBackoff: false,
                        expectedStopVersion: schedule.StopVersion,
                        isAutomatic: true,
                        CancellationToken.None);
                }
            }
            catch (OperationCanceledException)
            {
                _logger.LogDebug("Restart cancelled for {DisplayName} ({AppId})",
                    schedule.DisplayName, schedule.AppId);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error during scheduled restart for {DisplayName} ({AppId})",
                    schedule.DisplayName, schedule.AppId);
            }
        }, schedule.Token);
    }

    private async Task StopInternalAsync(MonitoredAppState state, bool setPausedStatus, CancellationToken ct)
    {
        // Detach the process and all pending/in-flight restart tokens before terminating.
        Process? process;
        ManagedAppConfig configSnapshot;
        CancellationTokenSource? oldRestartCts;
        CancellationTokenSource? oldPeriodicCts;
        CancellationTokenSource? activeScheduledCts;
        Task? activeScheduledTask;
        AppStatusChangedEventArgs? immediateSnapshot = null;

        lock (_lock)
        {
            state.StopVersion++;
            configSnapshot = state.Config;

            if (setPausedStatus)
            {
                state.Config = state.Config with { IsPaused = true };
                state.Status = AppStatus.Paused;
            }

            process = state.Process;
            state.Process = null;

            oldRestartCts = Detach(ref state.RestartCts);
            oldPeriodicCts = Detach(ref state.ScheduledRestartCts);
            activeScheduledCts = Detach(ref state.ActiveScheduledRestartCts);
            activeScheduledTask = state.ActiveScheduledRestartTask;

            if (process is null)
            {
                if (!setPausedStatus && state.Status != AppStatus.Paused)
                {
                    state.Status = AppStatus.Stopped;
                }
                immediateSnapshot = SnapshotStatusLocked(state);
            }
        }

        CancelAndDispose(oldRestartCts);
        CancelAndDispose(oldPeriodicCts);
        CancelAndDispose(activeScheduledCts);

        // Wait for any in-flight scheduled restart to finish terminating its process
        // so Stop/Pause/Remove/Shutdown never leave an orphaned process behind.
        if (activeScheduledTask is not null)
        {
            try
            {
                await activeScheduledTask.WaitAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "In-flight scheduled restart ended with error during stop for {DisplayName}",
                    configSnapshot.DisplayName);
            }
        }

        if (process is null)
        {
            if (immediateSnapshot is not null)
            {
                RaiseStatusChanged(immediateSnapshot);
            }
            return;
        }

        var killed = false;
        using (process)
        {
            if (!HasExited(process))
            {
                try
                {
                    _logger.LogInformation("Stopping process for {DisplayName} ({AppId}) with PID {ProcessId}",
                        configSnapshot.DisplayName, configSnapshot.Id, process.Id);
                }
                catch (InvalidOperationException)
                {
                    // Process exited before PID was queried.
                }

                killed = TryKillProcessTree(process, configSnapshot.DisplayName);

                if (!HasExited(process))
                {
                    try
                    {
                        using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        waitCts.CancelAfter(KillWaitTimeout);
                        await process.WaitForExitAsync(waitCts.Token);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogDebug(ex, "Wait after kill ended for {DisplayName}", configSnapshot.DisplayName);
                    }
                }
            }
        }

        var exitTime = _backoffPolicy.TimeProvider.GetUtcNow();
        AppStatusChangedEventArgs finalSnapshot;
        lock (_lock)
        {
            if (killed)
            {
                state.LastExitTime = exitTime;
            }

            if (setPausedStatus)
            {
                state.Status = AppStatus.Paused;
            }
            else if (state.Status != AppStatus.Paused && state.Process is null && state.Status != AppStatus.Starting)
            {
                state.Status = AppStatus.Stopped;
            }

            finalSnapshot = SnapshotStatusLocked(state);
        }

        if (killed)
        {
            _ = _recoveryLog.LogEventAsync(configSnapshot.Id, new RecoveryEvent
            {
                Timestamp = exitTime,
                EventType = RecoveryEventType.Stopped
            });
        }

        RaiseStatusChanged(finalSnapshot);
    }

    private PeriodicRestartSchedule? TryCreatePeriodicScheduleLocked(
        MonitoredAppState state,
        bool fullIntervalFromNow,
        out CancellationTokenSource? previousCts)
    {
        previousCts = Detach(ref state.ScheduledRestartCts);

        if (_disposed || _autoRestartPaused || state.IsRemoved || state.Config.IsPaused ||
            !state.Config.ScheduledRestartEnabled || state.Status != AppStatus.Running)
        {
            return null;
        }

        var interval = TimeSpan.FromHours(Math.Clamp(state.Config.ScheduledRestartIntervalHours,
            ManagedAppConfig.MinScheduledRestartIntervalHours, ManagedAppConfig.MaxScheduledRestartIntervalHours));

        // Measure from the most recent start, so editing the app or resuming automatic
        // restarts does not push the restart back. Clamp to [minimum, interval] so both
        // overdue restarts and backward system-clock jumps stay safely bounded.
        var delay = interval;
        if (!fullIntervalFromNow && state.LastStartTime is { } lastStart)
        {
            delay = lastStart + interval - _backoffPolicy.TimeProvider.GetUtcNow();
            if (delay < _minimumScheduledRestartDelay)
            {
                delay = _minimumScheduledRestartDelay;
            }
            else if (delay > interval)
            {
                delay = interval;
            }
        }

        var cts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
        state.ScheduledRestartCts = cts;

        _logger.LogInformation("Scheduled periodic restart for {DisplayName} ({AppId}) in {Delay}",
            state.Config.DisplayName, state.Config.Id, delay);

        return new PeriodicRestartSchedule(state, delay, cts.Token, state.Config.DisplayName, state.Config.Id);
    }

    private void StartPeriodicRestartTask(PeriodicRestartSchedule schedule)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(schedule.Delay, schedule.Token);
                if (!schedule.Token.IsCancellationRequested)
                {
                    await PerformScheduledRestartAsync(schedule.State, schedule.Token);
                }
            }
            catch (OperationCanceledException)
            {
                _logger.LogDebug("Periodic restart cancelled for {DisplayName} ({AppId})",
                    schedule.DisplayName, schedule.AppId);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Periodic restart failed for {DisplayName} ({AppId})",
                    schedule.DisplayName, schedule.AppId);

                RestartSchedule? fallbackRestart = null;
                CancellationTokenSource? oldRestartCts = null;
                lock (_lock)
                {
                    if (schedule.State.Status is AppStatus.Stopped or AppStatus.Error &&
                        schedule.State.Process is null)
                    {
                        fallbackRestart = TryCreateRestartScheduleLocked(
                            schedule.State, schedule.State.StopVersion, out oldRestartCts);
                    }
                }

                CancelAndDispose(oldRestartCts);
                if (fallbackRestart is not null)
                {
                    StartRestartTask(fallbackRestart);
                }
            }
        }, schedule.Token);
    }

    private async Task PerformScheduledRestartAsync(MonitoredAppState state, CancellationToken scheduledTimerToken)
    {
        Process process;
        int stopVersion;
        ManagedAppConfig configSnapshot;
        CancellationTokenSource opCts;
        CancellationToken opToken;
        CancellationTokenSource? oldActiveCts;
        AppStatusChangedEventArgs stoppedSnapshot;
        var completionTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        lock (_lock)
        {
            var current = state.Process;
            if (_disposed || _autoRestartPaused || state.IsRemoved || state.Config.IsPaused ||
                state.Status != AppStatus.Running || scheduledTimerToken.IsCancellationRequested ||
                current is null || HasExited(current))
            {
                return;
            }

            // Detach the process before requesting exit so Exited cannot race this
            // restart, while still tracking StoppingProcess and ActiveScheduledRestartTask
            // so Stop/Remove/Dispose can cancel and kill it cleanly.
            process = current;
            state.Process = null;
            state.StoppingProcess = process;
            state.Status = AppStatus.Stopped;
            stopVersion = state.StopVersion;
            configSnapshot = state.Config;

            opCts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
            opToken = opCts.Token;
            oldActiveCts = Detach(ref state.ActiveScheduledRestartCts);
            state.ActiveScheduledRestartCts = opCts;
            state.ActiveScheduledRestartTask = completionTcs.Task;

            stoppedSnapshot = SnapshotStatusLocked(state);
        }

        CancelAndDispose(oldActiveCts);

        try
        {
            _logger.LogInformation("Performing scheduled restart for {DisplayName} ({AppId}) using {Method}",
                configSnapshot.DisplayName, configSnapshot.Id, configSnapshot.ScheduledRestartMethod);

            _ = _recoveryLog.LogEventAsync(configSnapshot.Id, new RecoveryEvent
            {
                Timestamp = _backoffPolicy.TimeProvider.GetUtcNow(),
                EventType = RecoveryEventType.ScheduledRestart
            });

            RaiseStatusChanged(stoppedSnapshot);

            try
            {
                if (configSnapshot.ScheduledRestartMethod == ScheduledRestartMethod.CtrlCThenY &&
                    !opToken.IsCancellationRequested)
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(opToken);
                    timeout.CancelAfter(_gracefulStopTimeout);
                    try
                    {
                        if (await _ctrlCSender(process, _logger, timeout.Token))
                        {
                            await process.WaitForExitAsync(timeout.Token);
                        }
                        else if (!HasExited(process))
                        {
                            _logger.LogWarning("Ctrl+C/Y could not be delivered to {DisplayName}; force-killing it",
                                configSnapshot.DisplayName);
                        }
                    }
                    catch (OperationCanceledException) when (!opToken.IsCancellationRequested)
                    {
                        _logger.LogWarning("Ctrl+C/Y shutdown timed out for {DisplayName}; force-killing it",
                            configSnapshot.DisplayName);
                    }
                    catch (OperationCanceledException)
                    {
                        _logger.LogInformation("Ctrl+C/Y shutdown interrupted by stop/shutdown for {DisplayName}; force-killing it",
                            configSnapshot.DisplayName);
                    }
                }
                else if (configSnapshot.ScheduledRestartMethod == ScheduledRestartMethod.GracefulCommand &&
                         !opToken.IsCancellationRequested)
                {
                    if (string.IsNullOrWhiteSpace(configSnapshot.GracefulShutdownCommand))
                    {
                        _logger.LogWarning(
                            "GracefulCommand scheduled restart configured without a command for {DisplayName}; force-killing it",
                            configSnapshot.DisplayName);
                    }
                    else
                    {
                        await RunGracefulShutdownCommandAsync(state, process, configSnapshot, opToken);
                    }
                }

                if (!HasExited(process))
                {
                    try
                    {
                        process.Kill(entireProcessTree: true);
                    }
                    catch (InvalidOperationException) when (HasExited(process))
                    {
                        // Process exited between HasExited and Kill.
                    }

                    if (!HasExited(process))
                    {
                        using var killWaitCts = new CancellationTokenSource(KillWaitTimeout);
                        try
                        {
                            await process.WaitForExitAsync(killWaitCts.Token);
                        }
                        catch (OperationCanceledException)
                        {
                            _logger.LogWarning("Timed out waiting for force-killed {DisplayName} to exit",
                                configSnapshot.DisplayName);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Could not stop {DisplayName} for its scheduled restart",
                    configSnapshot.DisplayName);

                if (!HasExited(process))
                {
                    var restored = false;
                    AppStatusChangedEventArgs? restoredSnapshot = null;
                    PeriodicRestartSchedule? restoredSchedule = null;
                    CancellationTokenSource? oldPeriodicCts = null;

                    lock (_lock)
                    {
                        if (ReferenceEquals(state.StoppingProcess, process))
                        {
                            state.StoppingProcess = null;
                        }

                        if (state.Process is null && !state.IsRemoved && !_disposed)
                        {
                            state.Process = process;
                            state.Status = AppStatus.Running;
                            restored = true;
                            restoredSnapshot = SnapshotStatusLocked(state);
                            restoredSchedule = TryCreatePeriodicScheduleLocked(
                                state, fullIntervalFromNow: true, out oldPeriodicCts);
                        }
                    }

                    CancelAndDispose(oldPeriodicCts);

                    if (restored)
                    {
                        if (restoredSnapshot is not null)
                        {
                            RaiseStatusChanged(restoredSnapshot);
                        }
                        if (restoredSchedule is not null)
                        {
                            StartPeriodicRestartTask(restoredSchedule);
                        }
                        if (HasExited(process))
                        {
                            OnProcessExited(state, process);
                        }
                    }
                    else
                    {
                        TryKillProcessTree(process, configSnapshot.DisplayName);
                        process.Dispose();
                    }

                    return;
                }
            }

            var exitCode = TryGetExitCode(process);
            var exitTime = _backoffPolicy.TimeProvider.GetUtcNow();
            process.Dispose();

            bool shouldRestart;
            lock (_lock)
            {
                if (ReferenceEquals(state.StoppingProcess, process))
                {
                    state.StoppingProcess = null;
                }

                state.LastExitTime = exitTime;
                state.LastExitCode = exitCode;

                shouldRestart = !_disposed && !_autoRestartPaused && !state.IsRemoved &&
                                !state.Config.IsPaused && state.Status != AppStatus.Paused &&
                                state.StopVersion == stopVersion;
            }

            if (shouldRestart)
            {
                await StartInternalAsync(
                    state,
                    resetBackoff: true,
                    expectedStopVersion: stopVersion,
                    isAutomatic: true,
                    CancellationToken.None);
            }
        }
        finally
        {
            CancellationTokenSource? ctsToDispose = null;
            lock (_lock)
            {
                if (ReferenceEquals(state.StoppingProcess, process))
                {
                    state.StoppingProcess = null;
                }

                if (ReferenceEquals(state.ActiveScheduledRestartCts, opCts))
                {
                    ctsToDispose = Detach(ref state.ActiveScheduledRestartCts);
                }

                if (ReferenceEquals(state.ActiveScheduledRestartTask, completionTcs.Task))
                {
                    state.ActiveScheduledRestartTask = null;
                }
            }

            CancelAndDispose(ctsToDispose);
            completionTcs.TrySetResult();
        }
    }

    private async Task RunGracefulShutdownCommandAsync(
        MonitoredAppState state,
        Process targetProcess,
        ManagedAppConfig configSnapshot,
        CancellationToken opToken)
    {
        Process? command = null;
        try
        {
            var commandStartInfo = new ProcessStartInfo
            {
                FileName = Infrastructure.SystemPaths.Cmd,
                // Pass the command verbatim inside one pair of quotes, which /s
                // strips. ArgumentList would escape embedded quotes as \", which
                // cmd does not understand. /d suppresses HKCU AutoRun commands.
                Arguments = $"/d /s /c \"{configSnapshot.GracefulShutdownCommand}\"",
                WorkingDirectory = ProcessLauncher.ResolveWorkingDirectory(configSnapshot),
                UseShellExecute = false,
                CreateNoWindow = true
            };

            using (ConsoleControlService.EnterProcessCreation())
            {
                command = Process.Start(commandStartInfo);
            }

            if (command is not null)
            {
                lock (_lock)
                {
                    state.GracefulCommandProcess = command;
                }
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(opToken);
            timeout.CancelAfter(_gracefulStopTimeout);

            if (command is not null)
            {
                await command.WaitForExitAsync(timeout.Token);
            }

            await targetProcess.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (!opToken.IsCancellationRequested)
        {
            _logger.LogWarning("Graceful shutdown timed out for {DisplayName}; force-killing it",
                configSnapshot.DisplayName);
            if (command is not null)
            {
                TryKillProcessTree(command, $"{configSnapshot.DisplayName} graceful shutdown command");
            }
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation("Graceful shutdown interrupted by stop/shutdown for {DisplayName}; force-killing it",
                configSnapshot.DisplayName);
            if (command is not null)
            {
                TryKillProcessTree(command, $"{configSnapshot.DisplayName} graceful shutdown command");
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Graceful shutdown command failed for {DisplayName}; force-killing it",
                configSnapshot.DisplayName);
            if (command is not null)
            {
                TryKillProcessTree(command, $"{configSnapshot.DisplayName} graceful shutdown command");
            }
        }
        finally
        {
            if (command is not null)
            {
                lock (_lock)
                {
                    if (ReferenceEquals(state.GracefulCommandProcess, command))
                    {
                        state.GracefulCommandProcess = null;
                    }
                }
                command.Dispose();
            }
        }
    }

    private bool WasStoppedSinceLocked(MonitoredAppState state, int stopVersion) =>
        _disposed || state.IsRemoved || state.StopVersion != stopVersion;

    private bool TryKillProcessTree(Process process, string displayName)
    {
        try
        {
            if (!HasExited(process))
            {
                process.Kill(entireProcessTree: true);
                return true;
            }
        }
        catch (InvalidOperationException)
        {
            // Process already exited.
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not terminate process tree for {DisplayName}", displayName);
        }

        return false;
    }

    /// <summary>
    /// HasExited that treats an already-disposed process (handled elsewhere) as exited.
    /// </summary>
    private static bool HasExited(Process process)
    {
        try
        {
            return process.HasExited;
        }
        catch (InvalidOperationException)
        {
            return true;
        }
    }

    private static int? TryGetExitCode(Process process)
    {
        try
        {
            return process.HasExited ? process.ExitCode : null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private static CancellationTokenSource? Detach(ref CancellationTokenSource? field)
    {
        var cts = field;
        field = null;
        return cts;
    }

    private static void CancelAndDispose(CancellationTokenSource? cts)
    {
        if (cts is null)
        {
            return;
        }

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already disposed elsewhere.
        }

        cts.Dispose();
    }

    private static AppStatusChangedEventArgs SnapshotStatusLocked(MonitoredAppState state) =>
        AppStatusChangedEventArgs.FromStatus(
            state.Config.Id,
            state.Status,
            state.LastStartTime,
            state.LastExitTime,
            state.LastExitCode,
            state.LastError);

    private void RaiseStatusChanged(AppStatusChangedEventArgs args)
    {
        StatusChanged?.Invoke(this, args);
    }

    public void Dispose()
    {
        var ctsToCancel = new List<CancellationTokenSource>();
        var processesToKill = new List<(Process Process, string Name)>();

        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;

            foreach (var state in _apps.Values)
            {
                state.IsRemoved = true;
                state.StopVersion++;

                if (Detach(ref state.RestartCts) is { } restartCts)
                {
                    ctsToCancel.Add(restartCts);
                }

                if (Detach(ref state.ScheduledRestartCts) is { } scheduledCts)
                {
                    ctsToCancel.Add(scheduledCts);
                }

                if (Detach(ref state.ActiveScheduledRestartCts) is { } activeCts)
                {
                    ctsToCancel.Add(activeCts);
                }

                if (state.Process is { } running)
                {
                    state.Process = null;
                    processesToKill.Add((running, state.Config.DisplayName));
                }

                if (state.StoppingProcess is { } stopping)
                {
                    state.StoppingProcess = null;
                    processesToKill.Add((stopping, state.Config.DisplayName));
                }

                if (state.GracefulCommandProcess is { } graceful)
                {
                    state.GracefulCommandProcess = null;
                    processesToKill.Add((graceful, $"{state.Config.DisplayName} graceful shutdown command"));
                }
            }

            _apps.Clear();
        }

        CancelAndDispose(_disposeCts);

        foreach (var cts in ctsToCancel)
        {
            CancelAndDispose(cts);
        }

        foreach (var (process, name) in processesToKill)
        {
            TryKillProcessTree(process, name);
            try
            {
                process.Dispose();
            }
            catch (ObjectDisposedException)
            {
                // Already disposed by concurrent completion.
            }
        }
    }

    private sealed record RestartSchedule(
        MonitoredAppState State,
        TimeSpan Delay,
        int StopVersion,
        CancellationToken Token,
        string DisplayName,
        Guid AppId);

    private sealed record PeriodicRestartSchedule(
        MonitoredAppState State,
        TimeSpan Delay,
        CancellationToken Token,
        string DisplayName,
        Guid AppId);
}
