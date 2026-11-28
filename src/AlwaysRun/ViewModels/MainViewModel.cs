using System.Collections.ObjectModel;
using AlwaysRun.Models;
using AlwaysRun.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using WpfApplication = System.Windows.Application;
using WpfMessageBox = System.Windows.MessageBox;
using WpfMessageBoxButton = System.Windows.MessageBoxButton;
using WpfMessageBoxImage = System.Windows.MessageBoxImage;
using WpfMessageBoxResult = System.Windows.MessageBoxResult;

namespace AlwaysRun.ViewModels;

/// <summary>
/// Main view model for the application window. Synchronizes with <see cref="IAppCoordinator"/>
/// so actions taken from either the WPF UI or the Remote Web UI stay live in both.
/// </summary>
public sealed partial class MainViewModel : ViewModelBase, IDisposable
{
    private readonly IAppCoordinator _coordinator;
    private readonly IWebUiService _webUiService;
    private readonly IShellService _shellService;
    private readonly IRecoveryLogService _recoveryLogService;
    private readonly ILogger<MainViewModel> _logger;
    private readonly Func<AddEditAppViewModel> _addEditVmFactory;

    private bool _suppressSettingSync;
    private bool _disposed;

    [ObservableProperty]
    private ObservableCollection<ManagedAppViewModel> _apps = [];

    [ObservableProperty]
    private ManagedAppViewModel? _selectedApp;

    [ObservableProperty]
    private bool _autoStartEnabled;

    [ObservableProperty]
    private bool _exitOnClose;

    [ObservableProperty]
    private bool _autoRestartPaused;

    [ObservableProperty]
    private bool _webUiEnabled;

    [ObservableProperty]
    private string _webUiStatusText = "Web UI: Off";

    [ObservableProperty]
    private string? _webUiPrimaryUrl;

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    private string _statusMessage = "Ready";

    public MainViewModel(
        IAppCoordinator coordinator,
        IWebUiService webUiService,
        IShellService shellService,
        IRecoveryLogService recoveryLogService,
        ILogger<MainViewModel> logger,
        Func<AddEditAppViewModel> addEditVmFactory)
    {
        _coordinator = coordinator;
        _webUiService = webUiService;
        _shellService = shellService;
        _recoveryLogService = recoveryLogService;
        _logger = logger;
        _addEditVmFactory = addEditVmFactory;

        _coordinator.StateChanged += OnCoordinatorStateChanged;
        _webUiService.StatusChanged += OnWebUiStatusChanged;
    }

    /// <summary>
    /// Event raised when an add/edit dialog should be shown.
    /// </summary>
    public event EventHandler<AddEditAppViewModel>? ShowAddEditDialogRequested;

    /// <summary>
    /// Event raised when the history dialog should be shown.
    /// </summary>
    public event EventHandler<HistoryViewModel>? ShowHistoryDialogRequested;

    /// <summary>
    /// Event raised when the Web UI settings dialog should be shown.
    /// </summary>
    public event EventHandler<WebUiSettingsViewModel>? ShowWebUiSettingsDialogRequested;

    /// <summary>
    /// Initializes the view model, loads configuration, starts apps, and starts the Web UI if enabled.
    /// </summary>
    public async Task InitializeAsync(CancellationToken ct = default)
    {
        IsLoading = true;
        StatusMessage = "Loading configuration...";

        try
        {
            _logger.LogInformation("Initializing MainViewModel");

            var initResult = await _coordinator.InitializeAsync(ct);
            var snapshot = _coordinator.GetSnapshot();
            ApplySnapshot(snapshot);

            if (!initResult.IsSuccess)
            {
                StatusMessage = $"Initialization failed: {initResult.Error}";
                return;
            }

            await _webUiService.ReconfigureAsync(
                snapshot.WebUiEnabled,
                snapshot.WebUiPort,
                snapshot.WebUiBindAddresses,
                ct);
            RefreshWebUiStatus();

            StatusMessage = $"Loaded {Apps.Count} application(s)";
            _logger.LogInformation("MainViewModel initialized with {AppCount} apps", Apps.Count);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error initializing MainViewModel");
            StatusMessage = $"Initialization failed: {ex.Message}";
        }
        finally
        {
            IsLoading = false;
        }
    }

    partial void OnAutoStartEnabledChanged(bool value)
    {
        if (!_suppressSettingSync && !IsLoading)
        {
            _ = SetAutoStartAsync(value);
        }
    }

    partial void OnExitOnCloseChanged(bool value)
    {
        if (!_suppressSettingSync && !IsLoading)
        {
            _ = _coordinator.SetExitOnCloseAsync(value);
        }
    }

    partial void OnAutoRestartPausedChanged(bool value)
    {
        if (!_suppressSettingSync && !IsLoading)
        {
            _ = SetAutoRestartPausedAsync(value);
        }
    }

    partial void OnWebUiEnabledChanged(bool value)
    {
        if (!_suppressSettingSync && !IsLoading)
        {
            _ = ToggleWebUiAsync(value);
        }
    }

    private async Task SetAutoRestartPausedAsync(bool paused)
    {
        try
        {
            await _coordinator.SetAutoRestartPausedAsync(paused);
            StatusMessage = paused
                ? "Automatic restarts paused; running applications were left alone"
                : "Automatic restarts resumed";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to update automatic restart pause state");
            StatusMessage = $"Failed to update restart pause: {ex.Message}";
        }
    }

    private async Task SetAutoStartAsync(bool enabled)
    {
        var result = await _coordinator.SetAutoStartEnabledAsync(enabled);
        if (!result.IsSuccess)
        {
            _logger.LogWarning("Failed to set auto-start: {Error}", result.Error);
            WithSuppressedSync(() => AutoStartEnabled = !enabled);
            StatusMessage = $"Failed to update auto-start: {result.Error}";
            return;
        }

        StatusMessage = enabled ? "Auto-start enabled" : "Auto-start disabled";
    }

    private async Task ToggleWebUiAsync(bool enabled)
    {
        var snapshot = _coordinator.GetSnapshot();
        var result = await _coordinator.SetWebUiSettingsAsync(
            enabled, snapshot.WebUiPort, snapshot.WebUiBindAddresses, snapshot.McpEnabled);
        if (!result.IsSuccess)
        {
            WithSuppressedSync(() => WebUiEnabled = !enabled);
            StatusMessage = $"Failed to update Web UI: {result.Error}";
            return;
        }

        await _webUiService.ReconfigureAsync(enabled, snapshot.WebUiPort, snapshot.WebUiBindAddresses);
        RefreshWebUiStatus();

        StatusMessage = enabled
            ? (_webUiService.IsRunning
                ? $"Web UI listening on {string.Join(", ", _webUiService.ListeningUrls)}"
                : $"Web UI failed to start: {_webUiService.LastError}")
            : "Web UI stopped";
    }

    [RelayCommand]
    private async Task ConfigureWebUiAsync()
    {
        var snapshot = _coordinator.GetSnapshot();
        var vm = new WebUiSettingsViewModel(
            snapshot.WebUiEnabled,
            snapshot.McpEnabled,
            snapshot.WebUiPort,
            snapshot.WebUiBindAddresses,
            _webUiService.ListeningUrls,
            _webUiService.McpEndpoints);

        ShowWebUiSettingsDialogRequested?.Invoke(this, vm);

        if (vm.DialogResult == true)
        {
            var result = await _coordinator.SetWebUiSettingsAsync(
                vm.WebUiEnabled,
                vm.ResultPort,
                vm.ResultBindAddresses,
                vm.McpEnabled);

            if (!result.IsSuccess)
            {
                StatusMessage = $"Web UI settings invalid: {result.Error}";
                return;
            }

            WithSuppressedSync(() => WebUiEnabled = vm.WebUiEnabled);
            await _webUiService.ReconfigureAsync(vm.WebUiEnabled, vm.ResultPort, vm.ResultBindAddresses);
            RefreshWebUiStatus();

            StatusMessage = vm.WebUiEnabled
                ? (_webUiService.IsRunning
                    ? $"Web UI listening on {string.Join(", ", _webUiService.ListeningUrls)}"
                    : $"Web UI failed to start: {_webUiService.LastError}")
                : "Web UI disabled";
        }
    }

    [RelayCommand(CanExecute = nameof(CanOpenWebUi))]
    private void OpenWebUi()
    {
        if (string.IsNullOrEmpty(WebUiPrimaryUrl))
        {
            return;
        }

        var result = _shellService.OpenUrl(WebUiPrimaryUrl);
        if (!result.IsSuccess)
        {
            StatusMessage = $"Failed to open Web UI: {result.Error}";
        }
    }

    private bool CanOpenWebUi() => !string.IsNullOrEmpty(WebUiPrimaryUrl);

    [RelayCommand]
    private async Task AddAsync()
    {
        _logger.LogDebug("Add command invoked");

        var vm = _addEditVmFactory();
        vm.IsEditMode = false;

        ShowAddEditDialogRequested?.Invoke(this, vm);

        if (vm.DialogResult == true && vm.ResultConfig is not null)
        {
            var result = await _coordinator.AddAppAsync(vm.ResultConfig);
            if (!result.IsSuccess || result.Value is null)
            {
                StatusMessage = $"Failed to add application: {result.Error}";
                return;
            }

            SelectedApp = Apps.FirstOrDefault(a => a.Id == result.Value.Id);
            StatusMessage = $"Added: {result.Value.DisplayName}";
        }
    }

    [RelayCommand(CanExecute = nameof(HasSelectedApp))]
    private async Task EditAsync()
    {
        if (SelectedApp is not { } app) return;

        _logger.LogDebug("Edit command invoked for {DisplayName}", app.DisplayName);

        var vm = _addEditVmFactory();
        vm.IsEditMode = true;
        vm.LoadFromConfig(app.ToConfig());

        ShowAddEditDialogRequested?.Invoke(this, vm);

        if (vm.DialogResult == true && vm.ResultConfig is not null)
        {
            var result = await _coordinator.UpdateAppAsync(vm.ResultConfig);
            if (!result.IsSuccess || result.Value is null)
            {
                StatusMessage = $"Failed to update application: {result.Error}";
                return;
            }

            StatusMessage = $"Updated: {result.Value.DisplayName}";
        }
    }

    [RelayCommand(CanExecute = nameof(HasSelectedApp))]
    private async Task RemoveAsync()
    {
        if (SelectedApp is not { } app) return;

        var confirm = WpfMessageBox.Show(
            $"Are you sure you want to remove '{app.DisplayName}'?",
            "Confirm Remove",
            WpfMessageBoxButton.YesNo,
            WpfMessageBoxImage.Question);

        if (confirm != WpfMessageBoxResult.Yes) return;

        var displayName = app.DisplayName;
        var result = await _coordinator.RemoveAppAsync(app.Id);
        if (!result.IsSuccess)
        {
            StatusMessage = $"Failed to remove application: {result.Error}";
            return;
        }

        SelectedApp = null;
        StatusMessage = $"Removed: {displayName}";
    }

    [RelayCommand(CanExecute = nameof(CanPauseSelected))]
    private async Task PauseAsync()
    {
        if (SelectedApp is not { } app) return;

        await _coordinator.PauseAppAsync(app.Id);
        StatusMessage = $"Paused: {app.DisplayName}";
        NotifyAppCommandsCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanResumeSelected))]
    private async Task ResumeAsync()
    {
        if (SelectedApp is not { } app) return;

        await _coordinator.ResumeAppAsync(app.Id);
        StatusMessage = $"Resumed: {app.DisplayName}";
        NotifyAppCommandsCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanStartSelected))]
    private async Task StartAsync()
    {
        if (SelectedApp is not { } app) return;

        StatusMessage = $"Starting: {app.DisplayName}...";
        await _coordinator.StartAppAsync(app.Id);

        StatusMessage = app.Status == AppStatus.Error
            ? $"Failed to start: {app.DisplayName}"
            : $"Started: {app.DisplayName}";
        NotifyAppCommandsCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanStopSelected))]
    private async Task StopAsync()
    {
        if (SelectedApp is not { } app) return;

        await _coordinator.StopAppAsync(app.Id);
        StatusMessage = $"Stopped: {app.DisplayName}";
        NotifyAppCommandsCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(HasSelectedApp))]
    private void OpenLocation()
    {
        if (SelectedApp is null) return;

        var result = _shellService.OpenFileLocation(SelectedApp.FilePath);
        if (!result.IsSuccess)
        {
            StatusMessage = $"Failed to open location: {result.Error}";
        }
    }

    [RelayCommand(CanExecute = nameof(HasSelectedApp))]
    private void ShowHistory()
    {
        if (SelectedApp is null) return;

        var vm = new HistoryViewModel(_recoveryLogService, SelectedApp.Id, SelectedApp.DisplayName);
        ShowHistoryDialogRequested?.Invoke(this, vm);
    }

    [RelayCommand]
    private async Task StartAllAsync()
    {
        StatusMessage = "Starting all applications...";
        await _coordinator.StartAllAsync();
        StatusMessage = "All applications started";
        NotifyAppCommandsCanExecuteChanged();
    }

    [RelayCommand]
    private async Task StopAllAsync()
    {
        StatusMessage = "Stopping all applications...";
        await _coordinator.StopAllAsync();
        StatusMessage = "All applications stopped";
        NotifyAppCommandsCanExecuteChanged();
    }

    [RelayCommand]
    private async Task PauseAllAsync()
    {
        if (IsLoading) return;

        await _coordinator.PauseAllAsync();
        StatusMessage = "All applications paused";
        NotifyAppCommandsCanExecuteChanged();
    }

    [RelayCommand]
    private async Task ResumeAllAsync()
    {
        if (IsLoading) return;

        await _coordinator.ResumeAllAsync();
        StatusMessage = "All applications resumed";
        NotifyAppCommandsCanExecuteChanged();
    }

    private bool HasSelectedApp() => SelectedApp is not null;
    private bool CanPauseSelected() => SelectedApp is not null && !SelectedApp.IsPaused;
    private bool CanResumeSelected() => SelectedApp is not null && SelectedApp.IsPaused;
    private bool CanStartSelected() => SelectedApp is not null && SelectedApp.CanStart;
    private bool CanStopSelected() => SelectedApp is not null && SelectedApp.CanStop;

    private void NotifyAppCommandsCanExecuteChanged()
    {
        PauseCommand.NotifyCanExecuteChanged();
        ResumeCommand.NotifyCanExecuteChanged();
        StartCommand.NotifyCanExecuteChanged();
        StopCommand.NotifyCanExecuteChanged();
    }

    partial void OnSelectedAppChanged(ManagedAppViewModel? value)
    {
        EditCommand.NotifyCanExecuteChanged();
        RemoveCommand.NotifyCanExecuteChanged();
        OpenLocationCommand.NotifyCanExecuteChanged();
        ShowHistoryCommand.NotifyCanExecuteChanged();
        NotifyAppCommandsCanExecuteChanged();
    }

    private void OnCoordinatorStateChanged(object? sender, AppStateSnapshot snapshot) =>
        RunOnUiThread(() => ApplySnapshot(snapshot));

    private void OnWebUiStatusChanged(object? sender, EventArgs e) =>
        RunOnUiThread(RefreshWebUiStatus);

    private void RunOnUiThread(Action action)
    {
        var dispatcher = WpfApplication.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            action();
            return;
        }

        dispatcher.InvokeAsync(action);
    }

    private void ApplySnapshot(AppStateSnapshot snapshot)
    {
        WithSuppressedSync(() =>
        {
            AutoStartEnabled = snapshot.AutoStartEnabled;
            ExitOnClose = snapshot.ExitOnClose;
            AutoRestartPaused = snapshot.AutoRestartPaused;
            WebUiEnabled = snapshot.WebUiEnabled;
        });

        var incomingIds = new HashSet<Guid>(snapshot.Apps.Select(a => a.Id));

        // Remove deleted apps
        for (var i = Apps.Count - 1; i >= 0; i--)
        {
            if (!incomingIds.Contains(Apps[i].Id))
            {
                if (ReferenceEquals(SelectedApp, Apps[i]))
                {
                    SelectedApp = null;
                }
                Apps.RemoveAt(i);
            }
        }

        // Add or update existing apps in place so selection and scroll position stay intact.
        foreach (var item in snapshot.Apps)
        {
            var existing = Apps.FirstOrDefault(a => a.Id == item.Id);
            if (existing is null)
            {
                var vm = ManagedAppViewModel.FromConfig(item.ToConfig());
                vm.Status = item.Status;
                vm.ErrorMessage = item.ErrorMessage;
                Apps.Add(vm);
            }
            else
            {
                existing.DisplayName = item.DisplayName;
                existing.FilePath = item.FilePath;
                existing.Arguments = item.Arguments;
                existing.WorkingDirectory = item.WorkingDirectory;
                existing.AppType = item.AppType;
                existing.IsPaused = item.IsPaused;
                existing.UsePowerShellBypass = item.UsePowerShellBypass;
                existing.RestartDelaySeconds = item.RestartDelaySeconds;
                existing.ScheduledRestartEnabled = item.ScheduledRestartEnabled;
                existing.ScheduledRestartIntervalHours = item.ScheduledRestartIntervalHours;
                existing.ScheduledRestartMethod = item.ScheduledRestartMethod;
                existing.GracefulShutdownCommand = item.GracefulShutdownCommand;
                existing.Status = item.Status;
                existing.LastStartTime = item.LastStartTime;
                existing.LastExitTime = item.LastExitTime;
                existing.LastExitCode = item.LastExitCode;
                existing.ErrorMessage = item.ErrorMessage;
            }
        }

        NotifyAppCommandsCanExecuteChanged();
    }

    private void RefreshWebUiStatus()
    {
        if (_webUiService.IsRunning && _webUiService.ListeningUrls.Count > 0)
        {
            WebUiPrimaryUrl = _webUiService.ListeningUrls[0];
            var mcpSuffix = _webUiService.McpEndpoints.Count > 0 ? "  (MCP: /mcp)" : string.Empty;
            WebUiStatusText = $"Web UI: {string.Join(" | ", _webUiService.ListeningUrls)}{mcpSuffix}";
        }
        else if (!string.IsNullOrEmpty(_webUiService.LastError))
        {
            WebUiPrimaryUrl = null;
            WebUiStatusText = $"Web UI Error: {_webUiService.LastError}";
        }
        else
        {
            WebUiPrimaryUrl = null;
            WebUiStatusText = "Web UI: Off";
        }

        OpenWebUiCommand.NotifyCanExecuteChanged();
    }

    private void WithSuppressedSync(Action action)
    {
        _suppressSettingSync = true;
        try
        {
            action();
        }
        finally
        {
            _suppressSettingSync = false;
        }
    }

    /// <summary>
    /// Cleanup when the application is closing.
    /// </summary>
    public async Task ShutdownAsync()
    {
        _logger.LogInformation("MainViewModel shutting down");
        await _webUiService.StopAsync();
        await _coordinator.ShutdownAsync();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _coordinator.StateChanged -= OnCoordinatorStateChanged;
        _webUiService.StatusChanged -= OnWebUiStatusChanged;
    }
}
