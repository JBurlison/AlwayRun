using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.Text;
using System.Xml.Linq;
using AlwaysRun.Infrastructure;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;

namespace AlwaysRun.Services;

/// <summary>
/// Manages auto-start with a Task Scheduler logon task. AlwaysRun requires
/// administrator rights, and Windows does not launch programs that need elevation
/// from the Run registry key at logon, so the task runs with highest privileges.
/// </summary>
public sealed class AutoStartService(ILogger<AutoStartService> logger) : IAutoStartService
{
    private const string LegacyRunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string AppName = "AlwaysRun";
    private static readonly XNamespace TaskNamespace = "http://schemas.microsoft.com/windows/2004/02/mit/task";

    // Serializes enable/disable so quick checkbox toggles cannot finish out of order.
    private readonly SemaphoreSlim _lock = new(1, 1);

    private static string TaskName => $"{AppName} ({Environment.UserName})";

    /// <inheritdoc/>
    public async ValueTask<Result> SetEnabledAsync(bool enabled, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            var result = enabled ? await RegisterTaskAsync(ct) : await DeleteTaskAsync(ct);
            if (result.IsSuccess)
            {
                // Older versions used the Run key, which never starts an elevated app.
                RemoveLegacyRunEntry();
            }

            return result;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Unexpected error when updating auto-start");
            return Result.Failure($"Unexpected error: {ex.Message}");
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <inheritdoc/>
    public async ValueTask<bool> IsEnabledAsync(CancellationToken ct = default)
    {
        try
        {
            var (exitCode, _) = await RunSchtasksAsync(["/Query", "/TN", TaskName], ct);
            var isEnabled = exitCode == 0 || HasLegacyRunEntry();
            logger.LogDebug("Auto-start is {Status}", isEnabled ? "enabled" : "disabled");
            return isEnabled;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Failed to check auto-start status");
            return false;
        }
    }

    private async Task<Result> RegisterTaskAsync(CancellationToken ct)
    {
        var exePath = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exePath))
        {
            logger.LogError("Could not determine application executable path");
            return Result.Failure("Could not determine application path.");
        }

        string userName;
        using (var identity = WindowsIdentity.GetCurrent())
        {
            userName = identity.Name;
        }

        var xmlPath = Path.Combine(Path.GetTempPath(), $"AlwaysRun-task-{Guid.NewGuid():N}.xml");
        try
        {
            // schtasks reads task XML reliably only as UTF-16.
            await File.WriteAllTextAsync(xmlPath, BuildTaskXml(exePath, userName), Encoding.Unicode, ct);

            var (exitCode, output) = await RunSchtasksAsync(
                ["/Create", "/TN", TaskName, "/XML", xmlPath, "/F"], ct);
            if (exitCode != 0)
            {
                logger.LogError("schtasks failed to create {TaskName} (exit code {ExitCode}): {Output}",
                    TaskName, exitCode, output);
                return Result.Failure($"Task Scheduler could not create the auto-start task: {output}");
            }

            logger.LogInformation("Auto-start enabled. Registered logon task {TaskName} for {ExePath}",
                TaskName, exePath);
            return Result.Success();
        }
        finally
        {
            try
            {
                File.Delete(xmlPath);
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Could not delete temporary task file {XmlPath}", xmlPath);
            }
        }
    }

    private async Task<Result> DeleteTaskAsync(CancellationToken ct)
    {
        var (queryExitCode, _) = await RunSchtasksAsync(["/Query", "/TN", TaskName], ct);
        if (queryExitCode != 0)
        {
            logger.LogInformation("Auto-start disabled. No logon task {TaskName} was registered", TaskName);
            return Result.Success();
        }

        var (exitCode, output) = await RunSchtasksAsync(["/Delete", "/TN", TaskName, "/F"], ct);
        if (exitCode != 0)
        {
            logger.LogError("schtasks failed to delete {TaskName} (exit code {ExitCode}): {Output}",
                TaskName, exitCode, output);
            return Result.Failure($"Task Scheduler could not remove the auto-start task: {output}");
        }

        logger.LogInformation("Auto-start disabled. Removed logon task {TaskName}", TaskName);
        return Result.Success();
    }

    /// <summary>
    /// Builds a logon task that runs AlwaysRun elevated for the current user. The
    /// settings override Task Scheduler defaults that do not suit a long-running
    /// supervisor: a 72-hour run limit, not starting on battery, and below-normal
    /// priority (which every managed app would inherit).
    /// </summary>
    private static string BuildTaskXml(string exePath, string userName)
    {
        var ns = TaskNamespace;
        var task = new XElement(ns + "Task",
            new XAttribute("version", "1.2"),
            new XElement(ns + "RegistrationInfo",
                new XElement(ns + "Description", "Starts AlwaysRun when you sign in.")),
            new XElement(ns + "Triggers",
                new XElement(ns + "LogonTrigger",
                    new XElement(ns + "Enabled", "true"),
                    new XElement(ns + "UserId", userName))),
            new XElement(ns + "Principals",
                new XElement(ns + "Principal",
                    new XAttribute("id", "Author"),
                    new XElement(ns + "UserId", userName),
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

    private static async Task<(int ExitCode, string Output)> RunSchtasksAsync(
        IReadOnlyList<string> arguments,
        CancellationToken ct)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = SystemPaths.Schtasks,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Could not start schtasks.exe.");

        var standardOutput = process.StandardOutput.ReadToEndAsync(ct);
        var standardError = process.StandardError.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct);

        var output = $"{await standardOutput}{await standardError}".Trim();
        return (process.ExitCode, output);
    }

    private bool HasLegacyRunEntry()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(LegacyRunKeyPath);
            return key?.GetValue(AppName) is not null;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not read the legacy Run key entry");
            return false;
        }
    }

    private void RemoveLegacyRunEntry()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(LegacyRunKeyPath, writable: true);
            if (key?.GetValue(AppName) is not null)
            {
                key.DeleteValue(AppName, throwOnMissingValue: false);
                logger.LogInformation("Removed legacy Run key entry {KeyPath}\\{AppName}", LegacyRunKeyPath, AppName);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not remove the legacy Run key entry");
        }
    }
}
