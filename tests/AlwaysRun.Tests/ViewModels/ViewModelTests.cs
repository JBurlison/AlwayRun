using System.IO;
using AlwaysRun.Infrastructure;
using AlwaysRun.Models;
using AlwaysRun.Services;
using AlwaysRun.ViewModels;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AlwaysRun.Tests.ViewModels;

public sealed class ViewModelTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _subDirA;
    private readonly string _subDirB;
    private readonly string _fileA;
    private readonly string _fileB;

    public ViewModelTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"AlwaysRun-VmTests-{Guid.NewGuid():N}");
        _subDirA = Path.Combine(_tempDir, "AppA");
        _subDirB = Path.Combine(_tempDir, "AppB");
        Directory.CreateDirectory(_subDirA);
        Directory.CreateDirectory(_subDirB);
        _fileA = Path.Combine(_subDirA, "appA.exe");
        _fileB = Path.Combine(_subDirB, "appB.exe");
        File.WriteAllText(_fileA, "stub");
        File.WriteAllText(_fileB, "stub");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("abc")]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("99999999999")]
    public void AddEditAppViewModel_InvalidRestartDelayTextBlocksSave(string badDelayText)
    {
        var vm = CreateAddEditVm();
        vm.DisplayName = "Valid";
        vm.FilePath = _fileA;
        Assert.True(vm.SaveCommand.CanExecute(null));

        vm.RestartDelaySecondsText = badDelayText;

        Assert.True(vm.HasValidationError);
        Assert.False(vm.SaveCommand.CanExecute(null));
    }

    [Theory]
    [InlineData("")]
    [InlineData("xyz")]
    [InlineData("0")]
    [InlineData("721")]
    public void AddEditAppViewModel_InvalidScheduledIntervalTextBlocksSaveWhenEnabled(string badIntervalText)
    {
        var vm = CreateAddEditVm();
        vm.DisplayName = "Valid";
        vm.FilePath = _fileA;
        vm.ScheduledRestartEnabled = true;
        Assert.True(vm.SaveCommand.CanExecute(null));

        vm.ScheduledRestartIntervalHoursText = badIntervalText;

        Assert.True(vm.HasValidationError);
        Assert.False(vm.SaveCommand.CanExecute(null));
    }

    [Fact]
    public void AddEditAppViewModel_UpdatesWorkingDirectoryWhenSwitchingFilesUnlessCustomized()
    {
        var vm = CreateAddEditVm();
        vm.DisplayName = "App";
        vm.FilePath = _fileA;
        Assert.Equal(_subDirA, vm.WorkingDirectory);

        // Still matches previous auto-filled directory -> should follow new file.
        vm.FilePath = _fileB;
        Assert.Equal(_subDirB, vm.WorkingDirectory);

        // User chooses a custom directory -> switching file preserves custom choice.
        vm.WorkingDirectory = _tempDir;
        vm.FilePath = _fileA;
        Assert.Equal(_tempDir, vm.WorkingDirectory);
    }

    [Fact]
    public void AddEditAppViewModel_ValidatesWorkingDirectoryAndGracefulCommandState()
    {
        var vm = CreateAddEditVm();
        vm.DisplayName = "App";
        vm.FilePath = _fileA;

        // Invalid working directory blocks save.
        vm.WorkingDirectory = Path.Combine(_tempDir, "DoesNotExist");
        Assert.True(vm.HasValidationError);
        Assert.False(vm.SaveCommand.CanExecute(null));

        // Restoring valid directory clears error.
        vm.WorkingDirectory = _subDirA;
        Assert.False(vm.HasValidationError);
        Assert.True(vm.SaveCommand.CanExecute(null));

        // IsGracefulCommandSelected tracks both toggle and stop method.
        Assert.False(vm.IsGracefulCommandSelected);
        vm.ScheduledRestartEnabled = true;
        vm.ScheduledRestartMethod = ScheduledRestartMethod.CtrlCThenY;
        Assert.False(vm.IsGracefulCommandSelected);
        Assert.True(vm.SaveCommand.CanExecute(null));

        vm.ScheduledRestartMethod = ScheduledRestartMethod.GracefulCommand;
        Assert.True(vm.IsGracefulCommandSelected);
        Assert.True(vm.HasValidationError);
        Assert.Contains("CtrlCThenY", vm.ValidationError);
        Assert.False(vm.SaveCommand.CanExecute(null));

        vm.GracefulShutdownCommand = "stop.cmd";
        Assert.False(vm.HasValidationError);
        Assert.True(vm.SaveCommand.CanExecute(null));
    }

    [Fact]
    public async Task MainViewModel_RefusesToOverwriteConfigWhenInitialLoadFailed()
    {
        var configService = new StubConfigService { ThrowOnLoad = true };
        var autoStart = new StubAutoStartService();
        using var vm = CreateMainVm(configService, autoStart);

        await vm.InitializeAsync();
        Assert.Contains("Initialization failed", vm.StatusMessage);

        // Toggling settings or calling PauseAll must NOT overwrite config.json with an empty list.
        vm.ExitOnClose = true;
        await vm.PauseAllCommand.ExecuteAsync(null);
        await Task.Delay(50);

        Assert.Equal(0, configService.SaveCallCount);
    }

    [Fact]
    public async Task MainViewModel_RevertsAutoStartCheckboxWhenRegistrationFails()
    {
        var configService = new StubConfigService();
        var autoStart = new StubAutoStartService
        {
            InitialEnabled = false,
            NextSetResult = Result.Failure("Access denied")
        };
        using var vm = CreateMainVm(configService, autoStart);

        await vm.InitializeAsync();
        Assert.False(vm.AutoStartEnabled);

        vm.AutoStartEnabled = true;
        await WaitUntilAsync(() => !vm.AutoStartEnabled && vm.StatusMessage.Contains("Access denied"));

        Assert.False(vm.AutoStartEnabled);
        Assert.Contains("Access denied", vm.StatusMessage);
    }

    [Fact]
    public async Task MainViewModel_PersistsAutoStartEnabledWhenRegistrationSucceeds()
    {
        var configService = new StubConfigService();
        var autoStart = new StubAutoStartService { InitialEnabled = false, NextSetResult = Result.Success() };
        using var vm = CreateMainVm(configService, autoStart);

        await vm.InitializeAsync();
        vm.AutoStartEnabled = true;

        await WaitUntilAsync(() => configService.SaveCallCount > 0);
        Assert.NotNull(configService.LastSaved);
        Assert.True(configService.LastSaved.AutoStartEnabled);
    }

    private AddEditAppViewModel CreateAddEditVm() =>
        new(new ValidationService(NullLogger<ValidationService>.Instance),
            NullLogger<AddEditAppViewModel>.Instance);

    private MainViewModel CreateMainVm(StubConfigService configService, StubAutoStartService autoStart) =>
        new(
            configService,
            new StubProcessMonitorService(),
            autoStart,
            new StubShellService(),
            new StubRecoveryLogService(),
            NullLogger<MainViewModel>.Instance,
            CreateAddEditVm);

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 2000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition() && Environment.TickCount64 < deadline)
        {
            await Task.Delay(10);
        }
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

    private sealed class StubConfigService : IConfigService
    {
        public bool ThrowOnLoad { get; set; }
        public int SaveCallCount { get; private set; }
        public AppConfiguration? LastSaved { get; private set; }

        public ValueTask<AppConfiguration> LoadAsync(CancellationToken ct = default)
        {
            if (ThrowOnLoad)
            {
                throw new IOException("Config file is locked");
            }

            return ValueTask.FromResult(AppConfiguration.CreateDefault());
        }

        public ValueTask SaveAsync(AppConfiguration config, CancellationToken ct = default)
        {
            SaveCallCount++;
            LastSaved = config;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class StubAutoStartService : IAutoStartService
    {
        public bool InitialEnabled { get; set; }
        public Result NextSetResult { get; set; } = Result.Success();

        public ValueTask<Result> SetEnabledAsync(bool enabled, CancellationToken ct = default) =>
            ValueTask.FromResult(NextSetResult);

        public ValueTask<bool> IsEnabledAsync(CancellationToken ct = default) =>
            ValueTask.FromResult(InitialEnabled);
    }

    private sealed class StubProcessMonitorService : IProcessMonitorService
    {
        public event EventHandler<AppStatusChangedEventArgs>? StatusChanged
        {
            add { }
            remove { }
        }
        public Task InitializeAsync(IEnumerable<ManagedAppConfig> apps, CancellationToken ct = default) => Task.CompletedTask;
        public Task UpdateAppAsync(ManagedAppConfig app, CancellationToken ct = default) => Task.CompletedTask;
        public Task RemoveAppAsync(Guid appId, CancellationToken ct = default) => Task.CompletedTask;
        public Task StartAllAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task StopAllAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task SetAutoRestartPausedAsync(bool paused, CancellationToken ct = default) => Task.CompletedTask;
        public Task StartAsync(Guid appId, CancellationToken ct = default) => Task.CompletedTask;
        public Task StopAsync(Guid appId, CancellationToken ct = default) => Task.CompletedTask;
        public Task PauseAsync(Guid appId, CancellationToken ct = default) => Task.CompletedTask;
        public Task ResumeAsync(Guid appId, CancellationToken ct = default) => Task.CompletedTask;
        public AppStatus GetStatus(Guid appId) => AppStatus.Stopped;
    }

    private sealed class StubShellService : IShellService
    {
        public Result OpenFileLocation(string filePath) => Result.Success();
    }

    private sealed class StubRecoveryLogService : IRecoveryLogService
    {
        public ValueTask LogEventAsync(Guid appId, RecoveryEvent recoveryEvent, CancellationToken ct = default) => ValueTask.CompletedTask;
        public ValueTask<IReadOnlyList<RecoveryEvent>> GetHistoryAsync(Guid appId, int maxEntries = 500, CancellationToken ct = default) =>
            ValueTask.FromResult<IReadOnlyList<RecoveryEvent>>([]);
        public ValueTask ClearHistoryAsync(Guid appId, CancellationToken ct = default) => ValueTask.CompletedTask;
    }
}
