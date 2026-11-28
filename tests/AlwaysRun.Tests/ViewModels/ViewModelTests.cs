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

        vm.FilePath = _fileB;
        Assert.Equal(_subDirB, vm.WorkingDirectory);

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

        vm.WorkingDirectory = Path.Combine(_tempDir, "DoesNotExist");
        Assert.True(vm.HasValidationError);
        Assert.False(vm.SaveCommand.CanExecute(null));

        vm.WorkingDirectory = _subDirA;
        Assert.False(vm.HasValidationError);
        Assert.True(vm.SaveCommand.CanExecute(null));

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
    public void WebUiSettingsViewModel_ValidatesInternalIpsAndPort()
    {
        var vm = new WebUiSettingsViewModel(true, true, 5080, ["127.0.0.1", "10.0.0.166"], [], []);
        Assert.False(vm.HasValidationError);
        Assert.True(vm.SaveCommand.CanExecute(null));
        Assert.True(vm.McpEnabled);

        // Reject public/WAN IP
        vm.BindAddressesText = "127.0.0.1, 8.8.8.8";
        Assert.True(vm.HasValidationError);
        Assert.False(vm.SaveCommand.CanExecute(null));

        // Reject wildcard
        vm.BindAddressesText = "0.0.0.0";
        Assert.True(vm.HasValidationError);
        Assert.False(vm.SaveCommand.CanExecute(null));

        // Valid internal IPs pass
        vm.BindAddressesText = "127.0.0.1, 10.0.0.166";
        Assert.False(vm.HasValidationError);
        Assert.True(vm.SaveCommand.CanExecute(null));

        // Reject bad port
        vm.PortText = "70000";
        Assert.True(vm.HasValidationError);
        Assert.False(vm.SaveCommand.CanExecute(null));

        vm.PortText = "5080";
        vm.SaveCommand.Execute(null);
        Assert.True(vm.DialogResult);
        Assert.Equal(5080, vm.ResultPort);
        Assert.Equal(["127.0.0.1", "10.0.0.166"], vm.ResultBindAddresses);
    }

    [Fact]
    public async Task MainViewModel_RefusesToOverwriteConfigWhenInitialLoadFailed()
    {
        var configService = new StubConfigService { ThrowOnLoad = true };
        var autoStart = new StubAutoStartService();
        var (coordinator, vm, _) = CreateMainStack(configService, autoStart);
        using var _c = coordinator;
        using var _v = vm;

        await vm.InitializeAsync();
        Assert.Contains("Initialization failed", vm.StatusMessage);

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
        var (coordinator, vm, _) = CreateMainStack(configService, autoStart);
        using var _c = coordinator;
        using var _v = vm;

        await vm.InitializeAsync();
        Assert.False(vm.AutoStartEnabled);

        vm.AutoStartEnabled = true;
        await WaitUntilAsync(() => !vm.AutoStartEnabled && vm.StatusMessage.Contains("Access denied"));

        Assert.False(vm.AutoStartEnabled);
        Assert.Contains("Access denied", vm.StatusMessage);
    }

    [Fact]
    public async Task MainViewModel_PersistsAutoStartEnabledAndSyncsWithRemoteCoordinatorChanges()
    {
        var configService = new StubConfigService();
        var autoStart = new StubAutoStartService { InitialEnabled = false, NextSetResult = Result.Success() };
        var (coordinator, vm, webUi) = CreateMainStack(configService, autoStart);
        using var _c = coordinator;
        using var _v = vm;

        await vm.InitializeAsync();
        Assert.True(webUi.IsRunning);

        vm.AutoStartEnabled = true;
        await WaitUntilAsync(() => configService.SaveCallCount > 0);
        Assert.NotNull(configService.LastSaved);
        Assert.True(configService.LastSaved.AutoStartEnabled);

        // Simulate a remote Web UI client adding an app via IAppCoordinator
        var addResult = await coordinator.AddAppAsync(ManagedAppConfig.Create("RemoteApp", _fileA, AppType.Exe, _subDirA));
        Assert.True(addResult.IsSuccess);
        Assert.Single(vm.Apps);
        Assert.Equal("RemoteApp", vm.Apps[0].DisplayName);

        // Simulate remote Web UI removing it
        var removeResult = await coordinator.RemoveAppAsync(addResult.Value!.Id);
        Assert.True(removeResult.IsSuccess);
        Assert.Empty(vm.Apps);
    }

    private AddEditAppViewModel CreateAddEditVm() =>
        new(new ValidationService(NullLogger<ValidationService>.Instance),
            NullLogger<AddEditAppViewModel>.Instance);

    private (AppCoordinator Coordinator, MainViewModel Vm, StubWebUiService WebUi) CreateMainStack(
        StubConfigService configService,
        StubAutoStartService autoStart)
    {
        var recovery = new StubRecoveryLogService();
        var coordinator = new AppCoordinator(
            configService,
            new StubProcessMonitorService(),
            autoStart,
            recovery,
            new ValidationService(NullLogger<ValidationService>.Instance),
            NullLogger<AppCoordinator>.Instance);

        var webUi = new StubWebUiService();
        var vm = new MainViewModel(
            coordinator,
            webUi,
            new StubShellService(),
            recovery,
            NullLogger<MainViewModel>.Instance,
            CreateAddEditVm);

        return (coordinator, vm, webUi);
    }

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

    private sealed class StubWebUiService : IWebUiService
    {
        public bool IsRunning { get; private set; }
        public IReadOnlyList<string> ListeningUrls { get; private set; } = [];
        public IReadOnlyList<string> McpEndpoints => IsRunning ? ListeningUrls.Select(u => $"{u}/mcp").ToList() : [];
        public string? LastError => null;
        public event EventHandler? StatusChanged;

        public Task ReconfigureAsync(bool enabled, int port, IReadOnlyList<string> bindAddresses, CancellationToken ct = default)
        {
            IsRunning = enabled;
            ListeningUrls = enabled ? [$"http://127.0.0.1:{port}"] : [];
            StatusChanged?.Invoke(this, EventArgs.Empty);
            return Task.CompletedTask;
        }

        public Task StopAsync()
        {
            IsRunning = false;
            ListeningUrls = [];
            return Task.CompletedTask;
        }

        public void Dispose() { }
    }

    private sealed class StubShellService : IShellService
    {
        public Result OpenFileLocation(string filePath) => Result.Success();
        public Result OpenUrl(string url) => Result.Success();
    }

    private sealed class StubRecoveryLogService : IRecoveryLogService
    {
        public ValueTask LogEventAsync(Guid appId, RecoveryEvent recoveryEvent, CancellationToken ct = default) => ValueTask.CompletedTask;
        public ValueTask<IReadOnlyList<RecoveryEvent>> GetHistoryAsync(Guid appId, int maxEntries = 500, CancellationToken ct = default) =>
            ValueTask.FromResult<IReadOnlyList<RecoveryEvent>>([]);
        public ValueTask ClearHistoryAsync(Guid appId, CancellationToken ct = default) => ValueTask.CompletedTask;
    }
}
