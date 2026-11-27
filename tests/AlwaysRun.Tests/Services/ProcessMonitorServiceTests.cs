using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using AlwaysRun.Infrastructure;
using AlwaysRun.Models;
using AlwaysRun.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AlwaysRun.Tests.Services;

public sealed class ProcessMonitorServiceTests : IDisposable
{
    private readonly List<int> _spawnedPids = [];

    private Process StartSleeperProcess()
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, "PING.EXE"),
            Arguments = "-n 60 127.0.0.1",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true
        };

        var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        Assert.True(process.Start());
        _spawnedPids.Add(process.Id);
        return process;
    }

    private Process StartFastExitingProcess(int exitCode = 7)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = SystemPaths.Cmd,
            Arguments = $"/d /c exit {exitCode}",
            UseShellExecute = false,
            CreateNoWindow = true
        };

        var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        Assert.True(process.Start());
        _spawnedPids.Add(process.Id);
        return process;
    }

    private static async Task<bool> WaitForProcessExitByPidAsync(int pid, int timeoutMs = 3000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (IsProcessExitedByPid(pid))
            {
                return true;
            }
            await Task.Delay(25);
        }

        return IsProcessExitedByPid(pid);
    }

    private static bool IsProcessExitedByPid(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return p.HasExited;
        }
        catch (ArgumentException)
        {
            return true;
        }
    }

    private static ManagedAppConfig CreateApp(string name = "TestApp", int restartDelaySeconds = 1) =>
        ManagedAppConfig.Create(name, @"C:\Windows\System32\PING.EXE", AppType.Exe, @"C:\Windows\System32",
            restartDelaySeconds: restartDelaySeconds);

    [Fact]
    public async Task StartAndStopAsync_TransitionsStatusesAndKillsProcess()
    {
        var launchedPid = 0;
        var launcher = new DelegateProcessLauncher(_ =>
        {
            var process = StartSleeperProcess();
            launchedPid = process.Id;
            return Result<Process>.Success(process);
        });
        var recoveryLog = new RecordingRecoveryLogService();

        using var monitor = new ProcessMonitorService(
            launcher, recoveryLog, new BackoffPolicy(), NullLogger<ProcessMonitorService>.Instance);

        var statuses = new ConcurrentQueue<AppStatus>();
        monitor.StatusChanged += (_, e) => statuses.Enqueue(e.Status);

        var app = CreateApp();
        await monitor.InitializeAsync([app]);
        await monitor.StartAsync(app.Id);

        Assert.Equal(AppStatus.Running, monitor.GetStatus(app.Id));
        Assert.NotEqual(0, launchedPid);
        Assert.False(IsProcessExitedByPid(launchedPid));

        await monitor.StopAsync(app.Id);

        Assert.Equal(AppStatus.Stopped, monitor.GetStatus(app.Id));
        Assert.True(await WaitForProcessExitByPidAsync(launchedPid));
        Assert.Contains(AppStatus.Starting, statuses);
        Assert.Contains(AppStatus.Running, statuses);
        Assert.Contains(AppStatus.Stopped, statuses);
    }

    [Fact]
    public async Task StopAsync_WhileLaunchInFlight_KillsNewProcessAndRemainsStopped()
    {
        var launchEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowLaunchFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var createdPid = 0;

        var launcher = new DelegateProcessLauncher(_ =>
        {
            launchEntered.TrySetResult();
            allowLaunchFinish.Task.GetAwaiter().GetResult();
            var process = StartSleeperProcess();
            createdPid = process.Id;
            return Result<Process>.Success(process);
        });

        using var monitor = new ProcessMonitorService(
            launcher, new RecordingRecoveryLogService(), new BackoffPolicy(), NullLogger<ProcessMonitorService>.Instance);

        var app = CreateApp();
        await monitor.InitializeAsync([app]);

        var startTask = monitor.StartAsync(app.Id);
        await launchEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var stopTask = monitor.StopAsync(app.Id);
        allowLaunchFinish.TrySetResult();

        await Task.WhenAll(startTask, stopTask);

        Assert.Equal(AppStatus.Stopped, monitor.GetStatus(app.Id));
        Assert.NotEqual(0, createdPid);
        Assert.True(await WaitForProcessExitByPidAsync(createdPid));
    }

    [Fact]
    public async Task PauseAsync_EmitsPausedWithoutSpuriousStoppedAndPreventsRestart()
    {
        var startCount = 0;
        var launcher = new DelegateProcessLauncher(_ =>
        {
            Interlocked.Increment(ref startCount);
            return Result<Process>.Success(StartSleeperProcess());
        });

        using var monitor = new ProcessMonitorService(
            launcher, new RecordingRecoveryLogService(), new BackoffPolicy(), NullLogger<ProcessMonitorService>.Instance);

        var statuses = new List<AppStatus>();
        monitor.StatusChanged += (_, e) =>
        {
            lock (statuses)
            {
                statuses.Add(e.Status);
            }
        };

        var app = CreateApp();
        await monitor.InitializeAsync([app]);
        await monitor.StartAsync(app.Id);
        statuses.Clear();

        await monitor.PauseAsync(app.Id);

        Assert.Equal(AppStatus.Paused, monitor.GetStatus(app.Id));
        lock (statuses)
        {
            Assert.Equal([AppStatus.Paused], statuses);
        }

        // Manual StartAsync must not start a paused app.
        await monitor.StartAsync(app.Id);
        Assert.Equal(1, startCount);
        Assert.Equal(AppStatus.Paused, monitor.GetStatus(app.Id));

        // ResumeAsync restarts it.
        await monitor.ResumeAsync(app.Id);
        Assert.Equal(2, startCount);
        Assert.Equal(AppStatus.Running, monitor.GetStatus(app.Id));
    }

    [Fact]
    public async Task StopAsync_InterruptsInFlightScheduledRestartAndPreventsOrphan()
    {
        var ctrlCStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ctrlCCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var startCount = 0;
        var firstPid = 0;

        var launcher = new DelegateProcessLauncher(_ =>
        {
            var count = Interlocked.Increment(ref startCount);
            var proc = StartSleeperProcess();
            if (count == 1)
            {
                firstPid = proc.Id;
            }
            return Result<Process>.Success(proc);
        });

        var clock = new AdvanceableTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var backoff = new BackoffPolicy(clock);

        using var monitor = new ProcessMonitorService(
            launcher,
            new RecordingRecoveryLogService(),
            backoff,
            NullLogger<ProcessMonitorService>.Instance,
            gracefulStopTimeout: TimeSpan.FromSeconds(30),
            minimumScheduledRestartDelay: TimeSpan.FromMilliseconds(50),
            ctrlCSender: async (_, _, ct) =>
            {
                ctrlCStarted.TrySetResult();
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(30), ct);
                    return true;
                }
                catch (OperationCanceledException)
                {
                    ctrlCCancelled.TrySetResult();
                    throw;
                }
            });

        var app = CreateApp() with
        {
            ScheduledRestartEnabled = true,
            ScheduledRestartIntervalHours = 1,
            ScheduledRestartMethod = ScheduledRestartMethod.CtrlCThenY
        };

        await monitor.InitializeAsync([app]);
        await monitor.StartAsync(app.Id);

        // Advance clock past the 1h interval and trigger reschedule via UpdateAppAsync so it fires in 50ms.
        clock.Advance(TimeSpan.FromHours(2));
        await monitor.UpdateAppAsync(app);

        await ctrlCStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Stop while the scheduled restart is stuck in its 30s Ctrl+C wait.
        await monitor.StopAsync(app.Id);

        await ctrlCCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotEqual(0, firstPid);
        Assert.True(await WaitForProcessExitByPidAsync(firstPid));
        Assert.Equal(AppStatus.Stopped, monitor.GetStatus(app.Id));
        Assert.Equal(1, startCount); // Must NOT have restarted after StopAsync.
    }

    [Fact]
    public async Task CrashRestart_TriggersAutomaticallyAndManualStartResetsBackoff()
    {
        var launchCount = 0;
        var secondRunning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var launcher = new DelegateProcessLauncher(_ =>
        {
            var n = Interlocked.Increment(ref launchCount);
            if (n == 1)
            {
                return Result<Process>.Success(StartFastExitingProcess(exitCode: 42));
            }

            return Result<Process>.Success(StartSleeperProcess());
        });

        var recoveryLog = new RecordingRecoveryLogService();
        using var monitor = new ProcessMonitorService(
            launcher,
            recoveryLog,
            new BackoffPolicy { JitterPercentage = 0 },
            NullLogger<ProcessMonitorService>.Instance);

        monitor.StatusChanged += (_, e) =>
        {
            if (e.Status == AppStatus.Running && Volatile.Read(ref launchCount) == 2)
            {
                secondRunning.TrySetResult();
            }
        };

        var app = CreateApp(restartDelaySeconds: 1);
        await monitor.InitializeAsync([app]);
        await monitor.StartAsync(app.Id);

        await secondRunning.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, launchCount);
        Assert.Equal(AppStatus.Running, monitor.GetStatus(app.Id));

        await monitor.StopAsync(app.Id);

        // Starting manually after a crash cycle should reset backoff and log Started (attempt 0).
        await monitor.StartAsync(app.Id);
        Assert.Equal(3, launchCount);
        Assert.Contains(recoveryLog.Events, e => e.EventType == RecoveryEventType.Crashed && e.ExitCode == 42);
        Assert.Contains(recoveryLog.Events, e => e.EventType == RecoveryEventType.Restarted && e.AttemptNumber == 1);
        Assert.Equal(2, recoveryLog.Events.Count(e => e.EventType == RecoveryEventType.Started && e.AttemptNumber == 0));
    }

    [Fact]
    public async Task SetAutoRestartPausedAsync_LeavesRunningAppAloneAndCancelsBackoff()
    {
        var launchCount = 0;
        var launcher = new DelegateProcessLauncher(app =>
        {
            Interlocked.Increment(ref launchCount);
            return app.DisplayName == "Failing"
                ? Result<Process>.Failure("boom")
                : Result<Process>.Success(StartSleeperProcess());
        });

        using var monitor = new ProcessMonitorService(
            launcher,
            new RecordingRecoveryLogService(),
            new BackoffPolicy { JitterPercentage = 0 },
            NullLogger<ProcessMonitorService>.Instance);

        var runningApp = CreateApp("Healthy");
        var failingApp = CreateApp("Failing", restartDelaySeconds: 1);
        await monitor.InitializeAsync([runningApp, failingApp]);

        await monitor.StartAsync(runningApp.Id);
        await monitor.StartAsync(failingApp.Id);
        Assert.Equal(AppStatus.Running, monitor.GetStatus(runningApp.Id));
        Assert.Equal(AppStatus.Error, monitor.GetStatus(failingApp.Id));

        await monitor.SetAutoRestartPausedAsync(true);
        var countAtPause = launchCount;

        // Wait past the 1-second restart delay to confirm backoff was cancelled.
        await Task.Delay(TimeSpan.FromMilliseconds(1300));
        Assert.Equal(AppStatus.Running, monitor.GetStatus(runningApp.Id));
        Assert.Equal(countAtPause, launchCount);
    }

    [Fact]
    public async Task Dispose_KillsInFlightScheduledRestartProcess()
    {
        var ctrlCStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pid = 0;

        var launcher = new DelegateProcessLauncher(_ =>
        {
            var proc = StartSleeperProcess();
            pid = proc.Id;
            return Result<Process>.Success(proc);
        });

        var clock = new AdvanceableTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var monitor = new ProcessMonitorService(
            launcher,
            new RecordingRecoveryLogService(),
            new BackoffPolicy(clock),
            NullLogger<ProcessMonitorService>.Instance,
            gracefulStopTimeout: TimeSpan.FromSeconds(30),
            minimumScheduledRestartDelay: TimeSpan.FromMilliseconds(50),
            ctrlCSender: async (_, _, ct) =>
            {
                ctrlCStarted.TrySetResult();
                await Task.Delay(TimeSpan.FromSeconds(30), ct);
                return true;
            });

        var app = CreateApp() with
        {
            ScheduledRestartEnabled = true,
            ScheduledRestartIntervalHours = 1,
            ScheduledRestartMethod = ScheduledRestartMethod.CtrlCThenY
        };

        await monitor.InitializeAsync([app]);
        await monitor.StartAsync(app.Id);
        clock.Advance(TimeSpan.FromHours(2));
        await monitor.UpdateAppAsync(app);
        await ctrlCStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        monitor.Dispose();

        Assert.NotEqual(0, pid);
        Assert.True(await WaitForProcessExitByPidAsync(pid));
    }

    public void Dispose()
    {
        foreach (var pid in _spawnedPids)
        {
            try
            {
                using var process = Process.GetProcessById(pid);
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch
            {
                // Already exited.
            }
        }
    }

    private sealed class DelegateProcessLauncher(Func<ManagedAppConfig, Result<Process>> handler) : IProcessLauncher
    {
        public Result<Process> Start(ManagedAppConfig app) => handler(app);
    }

    private sealed class RecordingRecoveryLogService : IRecoveryLogService
    {
        public ConcurrentBag<RecoveryEvent> Events { get; } = [];

        public ValueTask LogEventAsync(Guid appId, RecoveryEvent recoveryEvent, CancellationToken ct = default)
        {
            Events.Add(recoveryEvent);
            return ValueTask.CompletedTask;
        }

        public ValueTask<IReadOnlyList<RecoveryEvent>> GetHistoryAsync(Guid appId, int maxEntries = 500, CancellationToken ct = default) =>
            ValueTask.FromResult<IReadOnlyList<RecoveryEvent>>(Events.ToList());

        public ValueTask ClearHistoryAsync(Guid appId, CancellationToken ct = default) => ValueTask.CompletedTask;
    }

    private sealed class AdvanceableTimeProvider(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now += delta;
    }
}
