using System.Collections.Concurrent;
using System.Diagnostics;
using AlwaysRun.Infrastructure;
using AlwaysRun.Models;
using Microsoft.Extensions.Logging;

namespace AlwaysRun.Services;

/// <summary>
/// Internal state for a monitored application.
/// </summary>
internal sealed class MonitoredAppState : IDisposable
{
    public required ManagedAppConfig Config { get; set; }
    public Process? Process { get; set; }
    public AppStatus Status { get; set; } = AppStatus.Stopped;
    public int AttemptCount { get; set; }
    public DateTimeOffset? LastStartTime { get; set; }
    public DateTimeOffset? LastExitTime { get; set; }
    public int? LastExitCode { get; set; }
    public string? LastError { get; set; }
    public CancellationTokenSource? RestartCts { get; set; }
    public Task? RestartTask { get; set; }
    public CancellationTokenSource? ScheduledRestartCts { get; set; }
    public Task? ScheduledRestartTask { get; set; }
    public bool IsRemoved { get; set; }

    /// <summary>
    /// Incremented by every manual stop, pause, or removal. A scheduled restart that
    /// is already stopping the app only starts it again if this has not changed.
    /// </summary>
    public int StopVersion { get; set; }

    public void Dispose()
    {
        IsRemoved = true;

        RestartCts?.Cancel();
        RestartCts?.Dispose();
        RestartCts = null;

        ScheduledRestartCts?.Cancel();
        ScheduledRestartCts?.Dispose();
        ScheduledRestartCts = null;

        // Detach before killing so the Exited callback does not treat this as a crash.
        var process = Process;
        Process = null;

        try
        {
            if (process is { HasExited: false })
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // Ignore kill errors during dispose
        }

        process?.Dispose();
    }
}

/// <summary>
/// Manages process monitoring, exit handling, and restart scheduling with exponential backoff.
/// </summary>
public sealed class ProcessMonitorService(
    IProcessLauncher processLauncher,
    IRecoveryLogService recoveryLog,
    BackoffPolicy backoffPolicy,
    ILogger<ProcessMonitorService> logger) : IProcessMonitorService, IDisposable
{
    private static readonly TimeSpan GracefulStopTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MinimumScheduledRestartDelay = TimeSpan.FromMinutes(1);

    private readonly ConcurrentDictionary<Guid, MonitoredAppState> _apps = new();

    // Guards status transitions and ownership of MonitoredAppState.Process. Never
    // raise StatusChanged while holding it: handlers may wait on the UI thread.
    private readonly object _lock = new();
    private volatile bool _disposed;
    private volatile bool _autoRestartPaused;

    /// <inheritdoc/>
    public event EventHandler<AppStatusChangedEventArgs>? StatusChanged;

    /// <inheritdoc/>
    public Task InitializeAsync(IEnumerable<ManagedAppConfig> apps, CancellationToken ct = default)
    {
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
            logger.LogDebug("Initialized monitoring for {DisplayName} ({AppId}), IsPaused={IsPaused}",
                app.DisplayName, app.Id, app.IsPaused);
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public Task UpdateAppAsync(ManagedAppConfig app, CancellationToken ct = default)
    {
        if (_apps.TryGetValue(app.Id, out var state))
        {
            state.Config = app;
            if (state.Status == AppStatus.Running)
            {
                SchedulePeriodicRestart(state);
            }
            logger.LogInformation("Updated configuration for {DisplayName} ({AppId})", app.DisplayName, app.Id);
        }
        else
        {
            var newState = new MonitoredAppState
            {
                Config = app,
                Status = app.IsPaused ? AppStatus.Paused : AppStatus.Stopped
            };
            _apps[app.Id] = newState;
            logger.LogInformation("Added new app for monitoring: {DisplayName} ({AppId})", app.DisplayName, app.Id);
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public async Task RemoveAppAsync(Guid appId, CancellationToken ct = default)
    {
        if (_apps.TryRemove(appId, out var state))
        {
            logger.LogInformation("Removing app from monitoring: {DisplayName} ({AppId})",
                state.Config.DisplayName, appId);
            state.IsRemoved = true;
            await StopInternalAsync(state);
            state.Dispose();
        }
    }

    /// <inheritdoc/>
    public async Task StartAllAsync(CancellationToken ct = default)
    {
        logger.LogInformation("Starting all non-paused applications");

        var tasks = _apps.Values
            .Where(s => !s.Config.IsPaused && s.Status != AppStatus.Running && s.Status != AppStatus.Starting)
            .Select(s => StartInternalAsync(s, ct))
            .ToList();

        await Task.WhenAll(tasks);
    }

    /// <inheritdoc/>
    public async Task StopAllAsync(CancellationToken ct = default)
    {
        logger.LogInformation("Stopping all running applications");

        // Include apps that are not running: an app waiting out its restart backoff
        // (Stopped or Error) still has a pending restart that must be cancelled.
        var tasks = _apps.Values
            .Select(StopInternalAsync)
            .ToList();

        await Task.WhenAll(tasks);
    }

    /// <inheritdoc/>
    public async Task SetAutoRestartPausedAsync(bool paused, CancellationToken ct = default)
    {
        _autoRestartPaused = paused;
        logger.LogInformation("Automatic restarts {State}", paused ? "paused" : "resumed");

        if (paused)
        {
            foreach (var state in _apps.Values)
            {
                state.RestartCts?.Cancel();
                state.ScheduledRestartCts?.Cancel();
            }
            return;
        }

        foreach (var state in _apps.Values.Where(s => s.Status == AppStatus.Running))
        {
            SchedulePeriodicRestart(state);
        }

        await StartAllAsync(ct);
    }

    /// <inheritdoc/>
    public Task StartAsync(Guid appId, CancellationToken ct = default)
    {
        if (!_apps.TryGetValue(appId, out var state))
        {
            logger.LogWarning("Cannot start unknown app {AppId}", appId);
            return Task.CompletedTask;
        }

        return StartInternalAsync(state, ct);
    }

    /// <inheritdoc/>
    public Task StopAsync(Guid appId, CancellationToken ct = default)
    {
        if (!_apps.TryGetValue(appId, out var state))
        {
            logger.LogWarning("Cannot stop unknown app {AppId}", appId);
            return Task.CompletedTask;
        }

        return StopInternalAsync(state);
    }

    /// <inheritdoc/>
    public async Task PauseAsync(Guid appId, CancellationToken ct = default)
    {
        if (!_apps.TryGetValue(appId, out var state))
        {
            logger.LogWarning("Cannot pause unknown app {AppId}", appId);
            return;
        }

        logger.LogInformation("Pausing monitoring for {DisplayName} ({AppId})", state.Config.DisplayName, appId);
        state.Config = state.Config with { IsPaused = true };

        // Cancel any pending restart
        state.RestartCts?.Cancel();
        state.ScheduledRestartCts?.Cancel();

        // Stop the process if running
        await StopInternalAsync(state);

        state.Status = AppStatus.Paused;
        RaiseStatusChanged(state);

        _ = recoveryLog.LogEventAsync(appId, new RecoveryEvent
        {
            Timestamp = DateTimeOffset.UtcNow,
            EventType = RecoveryEventType.Paused
        });
    }

    /// <inheritdoc/>
    public Task ResumeAsync(Guid appId, CancellationToken ct = default)
    {
        if (!_apps.TryGetValue(appId, out var state))
        {
            logger.LogWarning("Cannot resume unknown app {AppId}", appId);
            return Task.CompletedTask;
        }

        if (state.Status != AppStatus.Paused)
        {
            logger.LogDebug("App {DisplayName} ({AppId}) is not paused, status={Status}",
                state.Config.DisplayName, appId, state.Status);
            return Task.CompletedTask;
        }

        logger.LogInformation("Resuming monitoring for {DisplayName} ({AppId})", state.Config.DisplayName, appId);
        state.Config = state.Config with { IsPaused = false };
        state.AttemptCount = 0; // Reset backoff on manual resume

        _ = recoveryLog.LogEventAsync(appId, new RecoveryEvent
        {
            Timestamp = DateTimeOffset.UtcNow,
            EventType = RecoveryEventType.Resumed
        });

        return StartInternalAsync(state, ct);
    }

    /// <inheritdoc/>
    public AppStatus GetStatus(Guid appId)
    {
        return _apps.TryGetValue(appId, out var state) ? state.Status : AppStatus.Stopped;
    }

    private Task StartInternalAsync(MonitoredAppState state, CancellationToken ct)
    {
        int stopVersion;
        lock (_lock)
        {
            if (_disposed || state.IsRemoved || state.Status is AppStatus.Running or AppStatus.Starting)
            {
                return Task.CompletedTask;
            }

            state.Status = AppStatus.Starting;
            state.LastError = null;
            stopVersion = state.StopVersion;
        }

        RaiseStatusChanged(state);

        logger.LogInformation("Starting {DisplayName} ({AppId}), attempt {Attempt}",
            state.Config.DisplayName, state.Config.Id, state.AttemptCount);

        var result = processLauncher.Start(state.Config);

        if (!result.IsSuccess || result.Value is null)
        {
            logger.LogError("Failed to start {DisplayName} ({AppId}): {Error}",
                state.Config.DisplayName, state.Config.Id, result.Error);

            if (WasStoppedSince(state, stopVersion))
            {
                // Stopped, paused, or removed while launching: keep that state.
                return Task.CompletedTask;
            }

            state.Status = AppStatus.Error;
            state.LastError = result.Error;
            RaiseStatusChanged(state);

            // Log failed restart attempt
            _ = recoveryLog.LogEventAsync(state.Config.Id, new RecoveryEvent
            {
                Timestamp = DateTimeOffset.UtcNow,
                EventType = RecoveryEventType.RestartFailed,
                AttemptNumber = state.AttemptCount,
                Error = result.Error
            });

            // Schedule restart with backoff
            ScheduleRestart(state);
            return Task.CompletedTask;
        }

        var process = result.Value;
        bool stoppedWhileLaunching;
        lock (_lock)
        {
            stoppedWhileLaunching = WasStoppedSince(state, stopVersion);
            if (!stoppedWhileLaunching)
            {
                state.Process = process;
                state.Status = AppStatus.Running;
                state.LastStartTime = DateTimeOffset.UtcNow;
                state.LastError = null;
            }
        }

        if (stoppedWhileLaunching)
        {
            // Stop was requested while the process was being created; honor it.
            logger.LogInformation("{DisplayName} ({AppId}) was stopped while starting; ending the new process",
                state.Config.DisplayName, state.Config.Id);
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not end the new process for {DisplayName}", state.Config.DisplayName);
            }
            process.Dispose();
            return Task.CompletedTask;
        }

        // Attach the exit handler right away. Restart lifecycle is managed through
        // state.RestartCts, not the caller's token. Exited is raised only once, so an
        // exit that happened before this line is handled by the check at the end.
        process.Exited += (_, _) => OnProcessExited(state, process);

        RaiseStatusChanged(state);

        // Log recovery event — differentiate initial start from restart
        var eventType = state.AttemptCount > 0 ? RecoveryEventType.Restarted : RecoveryEventType.Started;
        _ = recoveryLog.LogEventAsync(state.Config.Id, new RecoveryEvent
        {
            Timestamp = DateTimeOffset.UtcNow,
            EventType = eventType,
            AttemptNumber = state.AttemptCount
        });

        SchedulePeriodicRestart(state);

        if (ReferenceEquals(state.Process, process) && HasExited(process))
        {
            OnProcessExited(state, process);
        }

        return Task.CompletedTask;
    }

    private void OnProcessExited(MonitoredAppState state, Process exitedProcess)
    {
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
            }

            var exitCode = exitedProcess.ExitCode;
            var exitTime = DateTimeOffset.UtcNow;

            logger.LogInformation(
                "Process exited for {DisplayName} ({AppId}) with code {ExitCode}",
                state.Config.DisplayName, state.Config.Id, exitCode);

            state.LastExitTime = exitTime;
            state.LastExitCode = exitCode;
            exitedProcess.Dispose();
            state.ScheduledRestartCts?.Cancel();

            // Check if process ran long enough to reset backoff
            if (state.LastStartTime.HasValue && backoffPolicy.ShouldResetAttempts(state.LastStartTime.Value))
            {
                logger.LogDebug("Process {DisplayName} ({AppId}) ran healthy, resetting backoff",
                    state.Config.DisplayName, state.Config.Id);
                state.AttemptCount = 0;
            }

            // If paused, just update status and don't restart
            if (state.Config.IsPaused || state.Status == AppStatus.Paused)
            {
                state.Status = AppStatus.Paused;
                RaiseStatusChanged(state);
                return;
            }

            state.Status = AppStatus.Stopped;
            RaiseStatusChanged(state);

            // Log crash event
            var uptime = state.LastStartTime.HasValue
                ? exitTime - state.LastStartTime.Value
                : (TimeSpan?)null;

            _ = recoveryLog.LogEventAsync(state.Config.Id, new RecoveryEvent
            {
                Timestamp = exitTime,
                EventType = RecoveryEventType.Crashed,
                ExitCode = exitCode,
                Uptime = uptime,
                AttemptNumber = state.AttemptCount
            });

            // Schedule restart
            ScheduleRestart(state);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error handling process exit for {DisplayName} ({AppId})",
                state.Config.DisplayName, state.Config.Id);
        }
    }

    private void ScheduleRestart(MonitoredAppState state)
    {
        // Don't restart if paused
        if (_disposed || _autoRestartPaused || state.IsRemoved || state.Config.IsPaused ||
            state.Status == AppStatus.Paused)
        {
            return;
        }

        // Cancel any existing restart task
        state.RestartCts?.Cancel();
        state.RestartCts?.Dispose();
        var cts = new CancellationTokenSource();
        var token = cts.Token;
        state.RestartCts = cts;

        // Use the app's configured restart delay as the base. Clamp values from a
        // hand-edited config: 0 would restart a crashing app in a tight loop, and
        // Task.Delay rejects delays longer than about 49 days.
        var restartDelaySeconds = Math.Clamp(state.Config.RestartDelaySeconds,
            ManagedAppConfig.MinRestartDelaySeconds, ManagedAppConfig.MaxRestartDelaySeconds);
        var customInitialDelay = TimeSpan.FromSeconds(restartDelaySeconds);
        var delay = backoffPolicy.GetNextDelay(state.AttemptCount, addJitter: true, customInitialDelay);
        state.AttemptCount++;

        logger.LogInformation(
            "Scheduling restart for {DisplayName} ({AppId}) in {Delay:F1}s (attempt {Attempt})",
            state.Config.DisplayName, state.Config.Id, delay.TotalSeconds, state.AttemptCount);

        // Use the captured token, not state.RestartCts: stop/pause may replace or
        // dispose that source while this task is waiting.
        state.RestartTask = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delay, token);

                if (!token.IsCancellationRequested && !_autoRestartPaused && !state.IsRemoved)
                {
                    await StartInternalAsync(state, CancellationToken.None);
                }
            }
            catch (OperationCanceledException)
            {
                logger.LogDebug("Restart cancelled for {DisplayName} ({AppId})",
                    state.Config.DisplayName, state.Config.Id);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error during scheduled restart for {DisplayName} ({AppId})",
                    state.Config.DisplayName, state.Config.Id);
            }
        }, token);
    }

    private Task StopInternalAsync(MonitoredAppState state)
    {
        // Detach the process before terminating it. This makes the Exited callback a
        // no-op instead of an automatic restart request, and tells a scheduled
        // restart already in progress not to start the app again.
        Process? process;
        lock (_lock)
        {
            state.StopVersion++;
            process = state.Process;
            state.Process = null;
        }

        // Cancel pending restart
        state.RestartCts?.Cancel();
        state.RestartCts?.Dispose();
        state.RestartCts = null;
        state.ScheduledRestartCts?.Cancel();
        state.ScheduledRestartCts?.Dispose();
        state.ScheduledRestartCts = null;

        if (process is null)
        {
            if (state.Status != AppStatus.Paused)
            {
                state.Status = AppStatus.Stopped;
                RaiseStatusChanged(state);
            }
            return Task.CompletedTask;
        }

        if (HasExited(process))
        {
            process.Dispose();
            if (state.Status != AppStatus.Paused)
            {
                state.Status = AppStatus.Stopped;
                RaiseStatusChanged(state);
            }
            return Task.CompletedTask;
        }

        try
        {
            logger.LogInformation("Stopping process for {DisplayName} ({AppId}) with PID {ProcessId}",
                state.Config.DisplayName, state.Config.Id, process.Id);

            process.Kill(entireProcessTree: true);
            process.Dispose();
            state.LastExitTime = DateTimeOffset.UtcNow;

            _ = recoveryLog.LogEventAsync(state.Config.Id, new RecoveryEvent
            {
                Timestamp = DateTimeOffset.UtcNow,
                EventType = RecoveryEventType.Stopped
            });

            if (state.Status != AppStatus.Paused)
            {
                state.Status = AppStatus.Stopped;
                RaiseStatusChanged(state);
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error stopping process for {DisplayName} ({AppId})",
                state.Config.DisplayName, state.Config.Id);
        }

        return Task.CompletedTask;
    }

    private void SchedulePeriodicRestart(MonitoredAppState state, bool fullIntervalFromNow = false)
    {
        state.ScheduledRestartCts?.Cancel();
        state.ScheduledRestartCts?.Dispose();
        state.ScheduledRestartCts = null;

        if (_disposed || _autoRestartPaused || state.IsRemoved || state.Config.IsPaused ||
            !state.Config.ScheduledRestartEnabled || state.Status != AppStatus.Running)
        {
            return;
        }

        var interval = TimeSpan.FromHours(Math.Clamp(state.Config.ScheduledRestartIntervalHours,
            ManagedAppConfig.MinScheduledRestartIntervalHours, ManagedAppConfig.MaxScheduledRestartIntervalHours));

        // Measure from the most recent start, so editing the app or resuming automatic
        // restarts does not push the restart back. An overdue restart waits briefly.
        var delay = interval;
        if (!fullIntervalFromNow && state.LastStartTime is { } lastStart)
        {
            delay = lastStart + interval - DateTimeOffset.UtcNow;
            if (delay < MinimumScheduledRestartDelay)
            {
                delay = MinimumScheduledRestartDelay;
            }
        }

        var cts = new CancellationTokenSource();
        var token = cts.Token;
        state.ScheduledRestartCts = cts;
        logger.LogInformation("Scheduled periodic restart for {DisplayName} ({AppId}) in {Delay}",
            state.Config.DisplayName, state.Config.Id, delay);

        state.ScheduledRestartTask = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delay, token);
                if (!token.IsCancellationRequested && !_autoRestartPaused && !state.IsRemoved)
                {
                    // Once a due restart begins, finish the stop/start transition as
                    // one operation. The pause flag is checked again before restart.
                    await PerformScheduledRestartAsync(state, CancellationToken.None);
                }
            }
            catch (OperationCanceledException)
            {
                logger.LogDebug("Periodic restart cancelled for {DisplayName} ({AppId})",
                    state.Config.DisplayName, state.Config.Id);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Periodic restart failed for {DisplayName} ({AppId})",
                    state.Config.DisplayName, state.Config.Id);
                ScheduleRestart(state);
            }
        }, token);
    }

    private async Task PerformScheduledRestartAsync(MonitoredAppState state, CancellationToken ct)
    {
        Process process;
        int stopVersion;
        lock (_lock)
        {
            var current = state.Process;
            if (current is null || HasExited(current) || _autoRestartPaused ||
                state.Config.IsPaused || state.IsRemoved)
            {
                return;
            }

            // Make the old process stale before requesting exit. Its exit callback can
            // no longer race the explicit restart below.
            process = current;
            state.Process = null;
            state.Status = AppStatus.Stopped;
            stopVersion = state.StopVersion;
        }

        logger.LogInformation("Performing scheduled restart for {DisplayName} ({AppId}) using {Method}",
            state.Config.DisplayName, state.Config.Id, state.Config.ScheduledRestartMethod);

        _ = recoveryLog.LogEventAsync(state.Config.Id, new RecoveryEvent
        {
            Timestamp = DateTimeOffset.UtcNow,
            EventType = RecoveryEventType.ScheduledRestart
        });

        RaiseStatusChanged(state);

        try
        {
            if (state.Config.ScheduledRestartMethod == ScheduledRestartMethod.CtrlCThenY)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(GracefulStopTimeout);
                try
                {
                    if (await ConsoleControlService.SendCtrlCThenYAsync(process, logger, timeout.Token))
                    {
                        await process.WaitForExitAsync(timeout.Token);
                    }
                    else
                    {
                        logger.LogWarning("Ctrl+C/Y could not be delivered to {DisplayName}; force-killing it",
                            state.Config.DisplayName);
                    }
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    logger.LogWarning("Ctrl+C/Y shutdown timed out for {DisplayName}; force-killing it",
                        state.Config.DisplayName);
                }
            }

            if (state.Config.ScheduledRestartMethod == ScheduledRestartMethod.GracefulCommand &&
                !string.IsNullOrWhiteSpace(state.Config.GracefulShutdownCommand))
            {
                Process? command = null;
                try
                {
                    var commandStartInfo = new ProcessStartInfo
                    {
                        FileName = SystemPaths.Cmd,
                        // Pass the command verbatim inside one pair of quotes, which /s
                        // strips. ArgumentList would escape embedded quotes as \", which
                        // cmd does not understand.
                        Arguments = $"/d /s /c \"{state.Config.GracefulShutdownCommand}\"",
                        WorkingDirectory = state.Config.WorkingDirectory,
                        UseShellExecute = false,
                        CreateNoWindow = true
                    };

                    using (ConsoleControlService.EnterProcessCreation())
                    {
                        command = Process.Start(commandStartInfo);
                    }

                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeout.CancelAfter(GracefulStopTimeout);
                    if (command is not null)
                    {
                        await command.WaitForExitAsync(timeout.Token);
                    }
                    await process.WaitForExitAsync(timeout.Token);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    logger.LogWarning("Graceful shutdown timed out for {DisplayName}; force-killing it",
                        state.Config.DisplayName);
                    if (command is { HasExited: false })
                    {
                        command.Kill(entireProcessTree: true);
                    }
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Graceful shutdown command failed for {DisplayName}; force-killing it",
                        state.Config.DisplayName);
                }
                finally
                {
                    command?.Dispose();
                }
            }

            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(ct);
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not stop {DisplayName} for its scheduled restart",
                state.Config.DisplayName);

            if (!process.HasExited)
            {
                var restored = false;
                lock (_lock)
                {
                    // Track it again even if a stop was requested meanwhile: it is
                    // still running, and the user must be able to see and stop it.
                    if (state.Process is null && !state.IsRemoved)
                    {
                        state.Process = process;
                        state.Status = AppStatus.Running;
                        restored = true;
                    }
                }

                if (restored)
                {
                    RaiseStatusChanged(state);
                    SchedulePeriodicRestart(state, fullIntervalFromNow: true);
                }
                return;
            }
        }

        state.LastExitTime = DateTimeOffset.UtcNow;
        state.LastExitCode = process.ExitCode;
        process.Dispose();

        // Do not start it again if it was stopped, paused, or removed meanwhile.
        if (!_autoRestartPaused && !state.IsRemoved && !state.Config.IsPaused &&
            state.StopVersion == stopVersion)
        {
            state.AttemptCount = 0;
            await StartInternalAsync(state, ct);
        }
    }

    private bool WasStoppedSince(MonitoredAppState state, int stopVersion) =>
        _disposed || state.IsRemoved || state.StopVersion != stopVersion;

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

    private void RaiseStatusChanged(MonitoredAppState state)
    {
        StatusChanged?.Invoke(this, AppStatusChangedEventArgs.FromStatus(
            state.Config.Id,
            state.Status,
            state.LastStartTime,
            state.LastExitTime,
            state.LastExitCode,
            state.LastError));
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;

        foreach (var state in _apps.Values)
        {
            state.Dispose();
        }

        _apps.Clear();
    }
}
