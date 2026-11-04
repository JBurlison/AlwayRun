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
/// Main view model for the application window.
/// </summary>
public sealed partial class MainViewModel : ViewModelBase
{
    private readonly IConfigService _configService;
    private readonly IProcessMonitorService _processMonitor;
    private readonly IAutoStartService _autoStartService;
    private readonly IShellService _shellService;
    private readonly IRecoveryLogService _recoveryLogService;
    private readonly ILogger<MainViewModel> _logger;
    private readonly Func<AddEditAppViewModel> _addEditVmFactory;

    private AppConfiguration _currentConfig = AppConfiguration.CreateDefault();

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
    private bool _isLoading;

    [ObservableProperty]
    private string _statusMessage = "Ready";

    public MainViewModel(
        IConfigService configService,
        IProcessMonitorService processMonitor,
        IAutoStartService autoStartService,
        IShellService shellService,
        IRecoveryLogService recoveryLogService,
        ILogger<MainViewModel> logger,
        Func<AddEditAppViewModel> addEditVmFactory)
    {
        _configService = configService;
        _processMonitor = processMonitor;
        _autoStartService = autoStartService;
        _shellService = shellService;
        _recoveryLogService = recoveryLogService;
        _logger = logger;
        _addEditVmFactory = addEditVmFactory;

        _processMonitor.StatusChanged += OnStatusChanged;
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
    /// Initializes the view model and loads configuration.
    /// </summary>
    public async Task InitializeAsync(CancellationToken ct = default)
    {
        IsLoading = true;
        StatusMessage = "Loading configuration...";

        try
        {
            _logger.LogInformation("Initializing MainViewModel");

            // Load configuration
            _currentConfig = await _configService.LoadAsync(ct);

            // Populate apps collection
            Apps.Clear();
            foreach (var app in _currentConfig.Apps)
            {
                Apps.Add(ManagedAppViewModel.FromConfig(app));
            }

            // Set auto-start state
            AutoStartEnabled = await _autoStartService.IsEnabledAsync(ct);
            ExitOnClose = _currentConfig.ExitOnClose;
            AutoRestartPaused = _currentConfig.AutoRestartPaused;

            // Initialize process monitor
            await _processMonitor.InitializeAsync(_currentConfig.Apps, ct);

            if (AutoRestartPaused)
            {
                await _processMonitor.SetAutoRestartPausedAsync(true, ct);
            }

            // Start all non-paused apps unless automatic restarts are globally paused.
            if (!AutoRestartPaused)
            {
                await _processMonitor.StartAllAsync(ct);
            }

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
        // During load this only mirrors the current registration. Re-registering an
        // enabled task refreshes its path and migrates an old Run key entry, so it
        // still runs, but without a status message.
        _ = SetAutoStartAsync(value, reportSuccess: !IsLoading);
    }

    partial void OnExitOnCloseChanged(bool value)
    {
        if (!IsLoading)
        {
            _ = SaveConfigAsync();
        }
    }

    partial void OnAutoRestartPausedChanged(bool value)
    {
        if (!IsLoading)
        {
            _ = SetAutoRestartPausedAsync(value);
        }
    }

    private async Task SetAutoRestartPausedAsync(bool paused)
    {
        await _processMonitor.SetAutoRestartPausedAsync(paused);
        await SaveConfigAsync();
        StatusMessage = paused
            ? "Automatic restarts paused; running applications were left alone"
            : "Automatic restarts resumed";
    }

    private async Task SetAutoStartAsync(bool enabled, bool reportSuccess)
    {
        var result = await _autoStartService.SetEnabledAsync(enabled);
        if (!result.IsSuccess)
        {
            _logger.LogWarning("Failed to set auto-start: {Error}", result.Error);
            StatusMessage = $"Failed to update auto-start: {result.Error}";
        }
        else if (reportSuccess)
        {
            StatusMessage = enabled ? "Auto-start enabled" : "Auto-start disabled";
        }
    }

    [RelayCommand]
    private async Task AddAsync()
    {
        _logger.LogDebug("Add command invoked");

        var vm = _addEditVmFactory();
        vm.IsEditMode = false;

        ShowAddEditDialogRequested?.Invoke(this, vm);

        if (vm.DialogResult == true && vm.ResultConfig is not null)
        {
            var config = vm.ResultConfig;
            var appVm = ManagedAppViewModel.FromConfig(config);

            Apps.Add(appVm);
            SelectedApp = appVm;

            await _processMonitor.UpdateAppAsync(config);
            await SaveConfigAsync();

            // Start the new app if not paused
            if (!config.IsPaused)
            {
                await _processMonitor.StartAsync(config.Id);
            }

            StatusMessage = $"Added: {config.DisplayName}";
            _logger.LogInformation("Added new app: {DisplayName} ({AppId})", config.DisplayName, config.Id);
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
            var config = vm.ResultConfig;

            // Update the view model with editable properties
            app.DisplayName = config.DisplayName;
            app.FilePath = config.FilePath;
            app.Arguments = config.Arguments;
            app.WorkingDirectory = config.WorkingDirectory;
            app.AppType = config.AppType;
            app.UsePowerShellBypass = config.UsePowerShellBypass;
            app.RestartDelaySeconds = config.RestartDelaySeconds;
            app.ScheduledRestartEnabled = config.ScheduledRestartEnabled;
            app.ScheduledRestartIntervalHours = config.ScheduledRestartIntervalHours;
            app.ScheduledRestartMethod = config.ScheduledRestartMethod;
            app.GracefulShutdownCommand = config.GracefulShutdownCommand;

            // Use ToConfig() to preserve runtime state (IsPaused, timestamps) that
            // the dialog's ResultConfig does not carry.
            var updatedConfig = app.ToConfig();
            await _processMonitor.UpdateAppAsync(updatedConfig);
            await SaveConfigAsync();

            StatusMessage = $"Updated: {config.DisplayName}";
            _logger.LogInformation("Updated app: {DisplayName} ({AppId})", config.DisplayName, config.Id);
        }
    }

    [RelayCommand(CanExecute = nameof(HasSelectedApp))]
    private async Task RemoveAsync()
    {
        if (SelectedApp is not { } app) return;

        var result = WpfMessageBox.Show(
            $"Are you sure you want to remove '{app.DisplayName}'?",
            "Confirm Remove",
            WpfMessageBoxButton.YesNo,
            WpfMessageBoxImage.Question);

        if (result != WpfMessageBoxResult.Yes) return;

        var appId = app.Id;
        var displayName = app.DisplayName;

        _logger.LogInformation("Removing app: {DisplayName} ({AppId})", displayName, appId);

        await _processMonitor.RemoveAppAsync(appId);
        Apps.Remove(app);
        SelectedApp = null;

        await SaveConfigAsync();

        // Nothing can open this history once the app is gone.
        await _recoveryLogService.ClearHistoryAsync(appId);

        StatusMessage = $"Removed: {displayName}";
    }

    [RelayCommand(CanExecute = nameof(CanPauseSelected))]
    private async Task PauseAsync()
    {
        if (SelectedApp is not { } app) return;

        _logger.LogInformation("Pausing app: {DisplayName} ({AppId})", app.DisplayName, app.Id);

        app.IsPaused = true;
        await _processMonitor.PauseAsync(app.Id);
        await SaveConfigAsync();

        StatusMessage = $"Paused: {app.DisplayName}";
        NotifyAppCommandsCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanResumeSelected))]
    private async Task ResumeAsync()
    {
        if (SelectedApp is not { } app) return;

        _logger.LogInformation("Resuming app: {DisplayName} ({AppId})", app.DisplayName, app.Id);

        app.IsPaused = false;
        await _processMonitor.ResumeAsync(app.Id);
        await SaveConfigAsync();

        StatusMessage = $"Resumed: {app.DisplayName}";
        NotifyAppCommandsCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanStartSelected))]
    private async Task StartAsync()
    {
        if (SelectedApp is not { } app) return;

        _logger.LogInformation("Starting app: {DisplayName} ({AppId})", app.DisplayName, app.Id);

        await _processMonitor.StartAsync(app.Id);

        StatusMessage = $"Starting: {app.DisplayName}";
        NotifyAppCommandsCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanStopSelected))]
    private async Task StopAsync()
    {
        if (SelectedApp is not { } app) return;

        _logger.LogInformation("Stopping app: {DisplayName} ({AppId})", app.DisplayName, app.Id);

        await _processMonitor.StopAsync(app.Id);

        StatusMessage = $"Stopped: {app.DisplayName}";
        NotifyAppCommandsCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(HasSelectedApp))]
    private void OpenLocation()
    {
        if (SelectedApp is null) return;

        _logger.LogDebug("Opening location for {DisplayName}", SelectedApp.DisplayName);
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

        _logger.LogDebug("ShowHistory command invoked for {DisplayName}", SelectedApp.DisplayName);

        var vm = new HistoryViewModel(_recoveryLogService, SelectedApp.Id, SelectedApp.DisplayName);
        ShowHistoryDialogRequested?.Invoke(this, vm);
    }

    [RelayCommand]
    private async Task StartAllAsync()
    {
        _logger.LogInformation("Starting all applications");
        StatusMessage = "Starting all applications...";

        await _processMonitor.StartAllAsync();

        StatusMessage = "All applications started";
    }

    [RelayCommand]
    private async Task StopAllAsync()
    {
        _logger.LogInformation("Stopping all applications");
        StatusMessage = "Stopping all applications...";

        await _processMonitor.StopAllAsync();

        StatusMessage = "All applications stopped";
    }

    [RelayCommand]
    private async Task PauseAllAsync()
    {
        _logger.LogInformation("Pausing all applications");

        foreach (var app in Apps)
        {
            if (!app.IsPaused)
            {
                app.IsPaused = true;
                await _processMonitor.PauseAsync(app.Id);
            }
        }

        await SaveConfigAsync();
        StatusMessage = "All applications paused";
    }

    [RelayCommand]
    private async Task ResumeAllAsync()
    {
        _logger.LogInformation("Resuming all applications");

        foreach (var app in Apps)
        {
            if (app.IsPaused)
            {
                app.IsPaused = false;
                await _processMonitor.ResumeAsync(app.Id);
            }
        }

        await SaveConfigAsync();
        StatusMessage = "All applications resumed";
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

    private void OnStatusChanged(object? sender, AppStatusChangedEventArgs e)
    {
        var dispatcher = WpfApplication.Current?.Dispatcher;
        if (dispatcher is null)
        {
            return;
        }

        if (dispatcher.CheckAccess())
        {
            ApplyStatus(e);
            return;
        }

        // Queue rather than block: a synchronous Invoke from a monitor thread can
        // deadlock against a UI-thread call into the monitor. Queued updates keep
        // their order, and each event is a complete snapshot.
        dispatcher.InvokeAsync(() => ApplyStatus(e));
    }

    private void ApplyStatus(AppStatusChangedEventArgs e)
    {
        var app = Apps.FirstOrDefault(a => a.Id == e.AppId);
        if (app is null) return;

        app.Status = e.Status;
        app.LastStartTime = e.LastStartTime ?? app.LastStartTime;
        app.LastExitTime = e.LastExitTime ?? app.LastExitTime;
        app.LastExitCode = e.LastExitCode ?? app.LastExitCode;
        app.ErrorMessage = e.Error;

        _logger.LogDebug("Status updated for {DisplayName}: {Status}", app.DisplayName, e.Status);

        // Update command states when status changes
        if (app == SelectedApp)
        {
            NotifyAppCommandsCanExecuteChanged();
        }
    }

    private async Task SaveConfigAsync()
    {
        try
        {
            var apps = Apps.Select(a => a.ToConfig()).ToList();
            var config = _currentConfig with
            {
                Apps = apps,
                ExitOnClose = ExitOnClose,
                AutoRestartPaused = AutoRestartPaused
            };

            await _configService.SaveAsync(config);
            _currentConfig = config;

            _logger.LogDebug("Configuration saved with {AppCount} apps", apps.Count);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to save configuration");
            StatusMessage = "Failed to save configuration";
        }
    }

    /// <summary>
    /// Cleanup when the application is closing.
    /// </summary>
    public async Task ShutdownAsync()
    {
        _logger.LogInformation("MainViewModel shutting down");
        await _processMonitor.StopAllAsync();
    }
}
