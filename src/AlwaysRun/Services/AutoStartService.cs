using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Xml.Linq;
using AlwaysRun.Infrastructure;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;

namespace AlwaysRun.Services;

/// <summary>
/// Abstraction over Windows Task Scheduler operations so <see cref="AutoStartService"/>
/// can be unit-tested without modifying real system tasks.
/// </summary>
internal interface ITaskSchedulerClient
{
    bool TaskExists(string taskName);
    void RegisterTask(string taskName, string xml);
    void DeleteTask(string taskName);
}

/// <summary>
/// Manages auto-start with a Task Scheduler logon task via the Windows Task Scheduler
/// COM API (<c>Schedule.Service</c>). Passing task XML directly in memory avoids writing
/// privileged task definitions to user-writable <c>%TEMP%</c>, and using the user SID
/// works reliably for local, domain, Microsoft Account, and Entra ID users.
/// </summary>
public sealed class AutoStartService : IAutoStartService, IDisposable
{
    private const string LegacyRunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string AppName = "AlwaysRun";
    private static readonly XNamespace TaskNamespace = "http://schemas.microsoft.com/windows/2004/02/mit/task";
    private static readonly TimeSpan OperationTimeout = TimeSpan.FromSeconds(15);

    private readonly ILogger<AutoStartService> _logger;
    private readonly ITaskSchedulerClient _taskScheduler;
    private readonly Func<string?> _getProcessPath;
    private readonly Func<string> _getCurrentUserId;
    private readonly Func<string> _getTaskName;
    private readonly Func<bool> _hasLegacyRunEntry;
    private readonly Action _removeLegacyRunEntry;

    // Serializes enable/disable and status queries so quick toggles cannot race.
    private readonly SemaphoreSlim _lock = new(1, 1);

    public AutoStartService(ILogger<AutoStartService> logger)
        : this(
            logger,
            new WindowsTaskSchedulerClient(),
            () => Environment.ProcessPath,
            GetCurrentUserSidOrName,
            () => $"{AppName} ({Environment.UserName})",
            hasLegacyRunEntry: null,
            removeLegacyRunEntry: null)
    {
    }

    internal AutoStartService(
        ILogger<AutoStartService> logger,
        ITaskSchedulerClient taskScheduler,
        Func<string?> getProcessPath,
        Func<string> getCurrentUserId,
        Func<string> getTaskName,
        Func<bool>? hasLegacyRunEntry = null,
        Action? removeLegacyRunEntry = null)
    {
        _logger = logger;
        _taskScheduler = taskScheduler;
        _getProcessPath = getProcessPath;
        _getCurrentUserId = getCurrentUserId;
        _getTaskName = getTaskName;
        _hasLegacyRunEntry = hasLegacyRunEntry ?? HasLegacyRunEntryCore;
        _removeLegacyRunEntry = removeLegacyRunEntry ?? RemoveLegacyRunEntryCore;
    }

    /// <inheritdoc/>
    public async ValueTask<Result> SetEnabledAsync(bool enabled, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            var result = enabled
                ? await RegisterTaskAsync(ct)
                : await DeleteTaskAsync(ct);

            if (result.IsSuccess)
            {
                // Older versions used the Run key, which never starts an elevated app.
                _removeLegacyRunEntry();
            }

            return result;
        }
        catch (TimeoutException ex)
        {
            _logger.LogError(ex, "Timed out waiting for Task Scheduler while updating auto-start");
            return Result.Failure("Task Scheduler did not respond in time.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Unexpected error when updating auto-start");
            return Result.Failure($"Task Scheduler error: {ex.Message}");
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <inheritdoc/>
    public async ValueTask<bool> IsEnabledAsync(CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            var taskName = _getTaskName();
            var taskExists = await RunWithTimeoutAsync(() => _taskScheduler.TaskExists(taskName), ct);
            var isEnabled = taskExists || _hasLegacyRunEntry();
            _logger.LogDebug("Auto-start is {Status}", isEnabled ? "enabled" : "disabled");
            return isEnabled;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Failed to check auto-start status");
            return false;
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task<Result> RegisterTaskAsync(CancellationToken ct)
    {
        var exePath = _getProcessPath();
        if (string.IsNullOrEmpty(exePath))
        {
            _logger.LogError("Could not determine application executable path");
            return Result.Failure("Could not determine application path.");
        }

        var userId = _getCurrentUserId();
        var taskName = _getTaskName();
        var xml = BuildTaskXml(exePath, userId);

        await RunWithTimeoutAsync(() =>
        {
            _taskScheduler.RegisterTask(taskName, xml);
            return true;
        }, ct);

        _logger.LogInformation("Auto-start enabled. Registered logon task {TaskName} for {ExePath}",
            taskName, exePath);
        return Result.Success();
    }

    private async Task<Result> DeleteTaskAsync(CancellationToken ct)
    {
        var taskName = _getTaskName();
        var deleted = await RunWithTimeoutAsync(() =>
        {
            if (!_taskScheduler.TaskExists(taskName))
            {
                return false;
            }

            _taskScheduler.DeleteTask(taskName);
            return true;
        }, ct);

        if (!deleted)
        {
            _logger.LogInformation("Auto-start disabled. No logon task {TaskName} was registered", taskName);
            return Result.Success();
        }

        _logger.LogInformation("Auto-start disabled. Removed logon task {TaskName}", taskName);
        return Result.Success();
    }

    private static async Task<T> RunWithTimeoutAsync<T>(Func<T> action, CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(OperationTimeout);

        try
        {
            return await Task.Run(action, ct).WaitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("The Task Scheduler operation timed out.");
        }
    }

    private static string GetCurrentUserSidOrName()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return identity.User?.Value ?? identity.Name;
    }

    /// <summary>
    /// Builds a logon task that runs AlwaysRun elevated for the current user. The
    /// settings override Task Scheduler defaults that do not suit a long-running
    /// supervisor: a 72-hour run limit, not starting on battery, and below-normal
    /// priority (which every managed app would inherit).
    /// </summary>
    internal static string BuildTaskXml(string exePath, string userId)
    {
        var ns = TaskNamespace;
        var task = new XElement(ns + "Task",
            new XAttribute("version", "1.2"),
            new XElement(ns + "RegistrationInfo",
                new XElement(ns + "Description", "Starts AlwaysRun when you sign in.")),
            new XElement(ns + "Triggers",
                new XElement(ns + "LogonTrigger",
                    new XElement(ns + "Enabled", "true"),
                    new XElement(ns + "UserId", userId))),
            new XElement(ns + "Principals",
                new XElement(ns + "Principal",
                    new XAttribute("id", "Author"),
                    new XElement(ns + "UserId", userId),
                    new XElement(ns + "LogonType", "InteractiveToken"),
                    new XElement(ns + "RunLevel", "HighestAvailable"))),
            new XElement(ns + "Settings",
                new XElement(ns + "MultipleInstancesPolicy", "IgnoreNew"),
                new XElement(ns + "DisallowStartIfOnBatteries", "false"),
                new XElement(ns + "StopIfGoingOnBatteries", "false"),
                new XElement(ns + "ExecutionTimeLimit", "PT0S"),
                new XElement(ns + "Priority", "4")),
            new XElement(ns + "Actions",
                new XAttribute("Context", "Author"),
                new XElement(ns + "Exec",
                    new XElement(ns + "Command", $"\"{exePath}\""),
                    new XElement(ns + "WorkingDirectory", Path.GetDirectoryName(exePath) ?? string.Empty))));

        return "<?xml version=\"1.0\" encoding=\"UTF-16\"?>" + Environment.NewLine + task;
    }

    private bool HasLegacyRunEntryCore()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(LegacyRunKeyPath);
            return key?.GetValue(AppName) is not null;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not read the legacy Run key entry");
            return false;
        }
    }

    private void RemoveLegacyRunEntryCore()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(LegacyRunKeyPath, writable: true);
            if (key?.GetValue(AppName) is not null)
            {
                key.DeleteValue(AppName, throwOnMissingValue: false);
                _logger.LogInformation("Removed legacy Run key entry {KeyPath}\\{AppName}", LegacyRunKeyPath, AppName);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not remove the legacy Run key entry");
        }
    }

    public void Dispose()
    {
        _lock.Dispose();
    }

    private sealed class WindowsTaskSchedulerClient : ITaskSchedulerClient
    {
        private const int TaskCreateOrUpdate = 6;
        private const int TaskLogonInteractiveToken = 3;
        private const int HResultFileNotFound = unchecked((int)0x80070002);
        private const int HResultPathNotFound = unchecked((int)0x80070003);

        public bool TaskExists(string taskName) => WithRootFolder(folder =>
        {
            object? task = null;
            try
            {
                task = folder.GetTask(taskName);
                return task is not null;
            }
            catch (FileNotFoundException)
            {
                return false;
            }
            catch (DirectoryNotFoundException)
            {
                return false;
            }
            catch (COMException ex) when (ex.HResult is HResultFileNotFound or HResultPathNotFound)
            {
                return false;
            }
            finally
            {
                ReleaseComObject(task);
            }
        });

        public void RegisterTask(string taskName, string xml) => WithRootFolder(folder =>
        {
            object? registered = null;
            try
            {
                registered = folder.RegisterTask(
                    taskName,
                    xml,
                    TaskCreateOrUpdate,
                    null,
                    null,
                    TaskLogonInteractiveToken,
                    null);
            }
            finally
            {
                ReleaseComObject(registered);
            }
            return true;
        });

        public void DeleteTask(string taskName) => WithRootFolder(folder =>
        {
            try
            {
                folder.DeleteTask(taskName, 0);
            }
            catch (FileNotFoundException)
            {
                // Already deleted.
            }
            catch (COMException ex) when (ex.HResult is HResultFileNotFound or HResultPathNotFound)
            {
                // Already deleted.
            }
            return true;
        });

        private static T WithRootFolder<T>(Func<dynamic, T> action)
        {
            var schedulerType = Type.GetTypeFromProgID("Schedule.Service")
                ?? throw new InvalidOperationException("Windows Task Scheduler COM service is unavailable.");

            dynamic? service = null;
            dynamic? rootFolder = null;
            try
            {
                service = Activator.CreateInstance(schedulerType)
                    ?? throw new InvalidOperationException("Could not create Task Scheduler COM instance.");
                service.Connect();
                rootFolder = service.GetFolder("\\");
                return action(rootFolder);
            }
            finally
            {
                ReleaseComObject(rootFolder);
                ReleaseComObject(service);
            }
        }

        private static void ReleaseComObject(object? obj)
        {
            if (obj is not null && Marshal.IsComObject(obj))
            {
                Marshal.FinalReleaseComObject(obj);
            }
        }
    }
}
