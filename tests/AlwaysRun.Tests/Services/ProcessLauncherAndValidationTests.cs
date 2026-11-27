using System.IO;
using AlwaysRun.Infrastructure;
using AlwaysRun.Models;
using AlwaysRun.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AlwaysRun.Tests.Services;

public sealed class ProcessLauncherAndValidationTests : IDisposable
{
    private readonly string _tempDir;

    public ProcessLauncherAndValidationTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"AlwaysRun-LauncherTests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    [Fact]
    public void BuildStartInfo_BatchUsesCmdWithDisableAutoRunFlag()
    {
        var app = ManagedAppConfig.Create(
            "BatchApp",
            @"C:\My Scripts\run me.bat",
            AppType.Batch,
            @"C:\My Scripts",
            arguments: "--arg \"hello world\"");

        var startInfo = ProcessLauncher.BuildStartInfo(app);

        Assert.Equal(SystemPaths.Cmd, startInfo.FileName);
        Assert.Equal("/d /s /c \"\"C:\\My Scripts\\run me.bat\" --arg \"hello world\"\"", startInfo.Arguments);
        Assert.False(startInfo.UseShellExecute);
    }

    [Theory]
    [InlineData(true, "-NoProfile -ExecutionPolicy Bypass -File \"C:\\Scripts\\job.ps1\" -Name test")]
    [InlineData(false, "-NoProfile -File \"C:\\Scripts\\job.ps1\" -Name test")]
    public void BuildStartInfo_PowerShellRespectsBypassOption(bool bypass, string expectedArgs)
    {
        var app = ManagedAppConfig.Create(
            "PsApp",
            @"C:\Scripts\job.ps1",
            AppType.PowerShell,
            @"C:\Scripts",
            arguments: "-Name test",
            usePowerShellBypass: bypass);

        var startInfo = ProcessLauncher.BuildStartInfo(app);

        Assert.Equal(SystemPaths.PowerShell, startInfo.FileName);
        Assert.Equal(expectedArgs, startInfo.Arguments);
    }

    [Fact]
    public void ResolveWorkingDirectory_FallsBackToFileDirectoryWhenEmpty()
    {
        var app = ManagedAppConfig.Create("ExeApp", @"C:\Apps\Tool\tool.exe", AppType.Exe, string.Empty);
        Assert.Equal(@"C:\Apps\Tool", ProcessLauncher.ResolveWorkingDirectory(app));
    }

    [Fact]
    public void ProcessLauncher_FailsCleanlyForMissingFileOrMissingWorkingDirectory()
    {
        var launcher = new ProcessLauncher(NullLogger<ProcessLauncher>.Instance);

        var missingFileApp = ManagedAppConfig.Create("Missing", Path.Combine(_tempDir, "nope.exe"), AppType.Exe, _tempDir);
        var fileResult = launcher.Start(missingFileApp);
        Assert.False(fileResult.IsSuccess);
        Assert.Contains("File not found", fileResult.Error);

        var existingFile = Path.Combine(_tempDir, "dummy.bat");
        File.WriteAllText(existingFile, "@echo off");
        var missingDirApp = ManagedAppConfig.Create("BadDir", existingFile, AppType.Batch, Path.Combine(_tempDir, "missing-dir"));
        var dirResult = launcher.Start(missingDirApp);
        Assert.False(dirResult.IsSuccess);
        Assert.Contains("Working directory not found", dirResult.Error);
    }

    [Fact]
    public void ValidationService_ValidatesExtensionsFilesAndDisplayNames()
    {
        var validator = new ValidationService(NullLogger<ValidationService>.Instance);

        var batFile = Path.Combine(_tempDir, "sample.bat");
        var txtFile = Path.Combine(_tempDir, "notes.txt");
        File.WriteAllText(batFile, "@echo off");
        File.WriteAllText(txtFile, "hello");

        Assert.True(validator.ValidateManagedApp(batFile).IsSuccess);
        Assert.False(validator.ValidateManagedApp(txtFile).IsSuccess);
        Assert.False(validator.ValidateManagedApp(Path.Combine(_tempDir, "absent.exe")).IsSuccess);
        Assert.Equal(AppType.Batch, validator.ResolveAppType(batFile));
        Assert.Equal(AppType.PowerShell, validator.ResolveAppType(@"C:\a.PS1"));
        Assert.Equal(AppType.Exe, validator.ResolveAppType(@"C:\a.exe"));

        Assert.False(validator.ValidateDisplayName("   ").IsSuccess);
        Assert.False(validator.ValidateDisplayName(new string('A', 101)).IsSuccess);
        Assert.True(validator.ValidateDisplayName("Valid App").IsSuccess);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
            // Best-effort cleanup.
        }
    }
}
