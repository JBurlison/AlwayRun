using System.Diagnostics;
using System.IO;
using AlwaysRun.Infrastructure;
using AlwaysRun.Models;
using Microsoft.Extensions.Logging;

namespace AlwaysRun.Services;

/// <summary>
/// Launches processes based on application type (exe, ps1, bat/cmd).
/// </summary>
public sealed class ProcessLauncher(ILogger<ProcessLauncher> logger) : IProcessLauncher
{
    /// <inheritdoc/>
    public Result<Process> Start(ManagedAppConfig app)
    {
        if (!File.Exists(app.FilePath))
        {
            logger.LogError("File not found: {FilePath} for app {DisplayName} ({AppId})",
                app.FilePath, app.DisplayName, app.Id);
            return Result<Process>.Failure($"File not found: {app.FilePath}");
        }

        var workingDirectory = ResolveWorkingDirectory(app);
        if (!Directory.Exists(workingDirectory))
        {
            logger.LogError("Working directory not found: {WorkingDirectory} for app {DisplayName} ({AppId})",
                workingDirectory, app.DisplayName, app.Id);
            return Result<Process>.Failure($"Working directory not found: {workingDirectory}");
        }

        Process? process = null;
        try
        {
            var startInfo = BuildStartInfo(app, workingDirectory);

            logger.LogInformation(
                "Starting process for {DisplayName} ({AppId}): {FileName} {Arguments} in {WorkingDirectory}",
                app.DisplayName, app.Id, startInfo.FileName, startInfo.Arguments, startInfo.WorkingDirectory);

            process = new Process { StartInfo = startInfo };
            process.EnableRaisingEvents = true;

            bool started;
            using (ConsoleControlService.EnterProcessCreation())
            {
                started = process.Start();
            }

            if (!started)
            {
                logger.LogError("Failed to start process for {DisplayName} ({AppId})", app.DisplayName, app.Id);
                process.Dispose();
                return Result<Process>.Failure("Process.Start returned false.");
            }

            logger.LogInformation(
                "Process started for {DisplayName} ({AppId}) with PID {ProcessId}",
                app.DisplayName, app.Id, process.Id);

            return Result<Process>.Success(process);
        }
        catch (Exception ex)
        {
            process?.Dispose();
            logger.LogError(ex, "Exception starting process for {DisplayName} ({AppId}): {FilePath}",
                app.DisplayName, app.Id, app.FilePath);
            return Result<Process>.Failure($"Failed to start process: {ex.Message}");
        }
    }

    internal static string ResolveWorkingDirectory(ManagedAppConfig app)
    {
        if (!string.IsNullOrWhiteSpace(app.WorkingDirectory))
        {
            return app.WorkingDirectory.Trim();
        }

        return Path.GetDirectoryName(app.FilePath) ?? Environment.CurrentDirectory;
    }

    internal static ProcessStartInfo BuildStartInfo(ManagedAppConfig app, string? resolvedWorkingDirectory = null)
    {
        var workingDirectory = resolvedWorkingDirectory ?? ResolveWorkingDirectory(app);

        return app.AppType switch
        {
            AppType.Exe => new ProcessStartInfo
            {
                FileName = app.FilePath,
                Arguments = app.Arguments ?? string.Empty,
                WorkingDirectory = workingDirectory,
                UseShellExecute = false,
                CreateNoWindow = false
            },

            AppType.PowerShell => BuildPowerShellStartInfo(app, workingDirectory),

            AppType.Batch => new ProcessStartInfo
            {
                FileName = SystemPaths.Cmd,
                Arguments = BuildBatchArguments(app),
                WorkingDirectory = workingDirectory,
                UseShellExecute = false,
                CreateNoWindow = false
            },

            _ => throw new ArgumentOutOfRangeException(nameof(app), $"Unknown AppType: {app.AppType}")
        };
    }

    private static ProcessStartInfo BuildPowerShellStartInfo(ManagedAppConfig app, string workingDirectory)
    {
        var arguments = app.UsePowerShellBypass
            ? $"-NoProfile -ExecutionPolicy Bypass -File \"{app.FilePath}\""
            : $"-NoProfile -File \"{app.FilePath}\"";

        if (!string.IsNullOrEmpty(app.Arguments))
        {
            arguments += $" {app.Arguments}";
        }

        return new ProcessStartInfo
        {
            FileName = SystemPaths.PowerShell,
            Arguments = arguments,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = false
        };
    }

    private static string BuildBatchArguments(ManagedAppConfig app)
    {
        // /d prevents cmd from running HKCU\...\Command Processor\AutoRun as Administrator.
        // Without /s, cmd strips the first and last quote on the line whenever it
        // contains more than two, which breaks a quoted path followed by quoted
        // arguments. With /s it removes only the outer pair added here.
        var command = string.IsNullOrEmpty(app.Arguments)
            ? $"\"{app.FilePath}\""
            : $"\"{app.FilePath}\" {app.Arguments}";

        return $"/d /s /c \"{command}\"";
    }
}
