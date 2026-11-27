using System.Globalization;
using System.IO;
using AlwaysRun.Models;
using AlwaysRun.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Win32OpenFileDialog = Microsoft.Win32.OpenFileDialog;
using Win32OpenFolderDialog = Microsoft.Win32.OpenFolderDialog;

namespace AlwaysRun.ViewModels;

/// <summary>
/// View model for the Add/Edit application dialog.
/// </summary>
public sealed partial class AddEditAppViewModel : ViewModelBase
{
    private readonly IValidationService _validationService;
    private readonly ILogger<AddEditAppViewModel> _logger;

    private Guid _editingId = Guid.Empty;
    private string? _lastAutoWorkingDirectory;

    [ObservableProperty]
    private bool _isEditMode;

    [ObservableProperty]
    private string _windowTitle = "Add Application";

    [ObservableProperty]
    private string _displayName = string.Empty;

    [ObservableProperty]
    private string _filePath = string.Empty;

    [ObservableProperty]
    private string? _arguments;

    [ObservableProperty]
    private string _workingDirectory = string.Empty;

    [ObservableProperty]
    private bool _usePowerShellBypass;

    [ObservableProperty]
    private int _restartDelaySeconds = 2;

    [ObservableProperty]
    private string _restartDelaySecondsText = "2";

    [ObservableProperty]
    private bool _scheduledRestartEnabled;

    [ObservableProperty]
    private int _scheduledRestartIntervalHours = 24;

    [ObservableProperty]
    private string _scheduledRestartIntervalHoursText = "24";

    [ObservableProperty]
    private ScheduledRestartMethod _scheduledRestartMethod;

    [ObservableProperty]
    private string? _gracefulShutdownCommand;

    public IReadOnlyList<ScheduledRestartMethod> ScheduledRestartMethods { get; } =
        Enum.GetValues<ScheduledRestartMethod>();

    public bool IsGracefulCommandSelected =>
        ScheduledRestartEnabled && ScheduledRestartMethod == ScheduledRestartMethod.GracefulCommand;

    [ObservableProperty]
    private bool _showPowerShellBypass;

    [ObservableProperty]
    private string? _validationError;

    [ObservableProperty]
    private bool _hasValidationError;

    /// <summary>
    /// Gets or sets the dialog result.
    /// </summary>
    public bool? DialogResult { get; set; }

    /// <summary>
    /// Gets the result configuration after successful save.
    /// </summary>
    public ManagedAppConfig? ResultConfig { get; private set; }

    /// <summary>
    /// Event raised when the dialog should close.
    /// </summary>
    public event EventHandler<bool>? CloseRequested;

    public AddEditAppViewModel(
        IValidationService validationService,
        ILogger<AddEditAppViewModel> logger)
    {
        _validationService = validationService;
        _logger = logger;
    }

    partial void OnIsEditModeChanged(bool value)
    {
        WindowTitle = value ? "Edit Application" : "Add Application";
    }

    partial void OnFilePathChanged(string value)
    {
        UpdateAppType();
        UpdateWorkingDirectoryFromFilePath();
        ValidateForm();
    }

    partial void OnDisplayNameChanged(string value) => ValidateForm();

    partial void OnWorkingDirectoryChanged(string value) => ValidateForm();

    partial void OnRestartDelaySecondsChanged(int value)
    {
        var text = value.ToString(CultureInfo.InvariantCulture);
        if (!string.Equals(RestartDelaySecondsText, text, StringComparison.Ordinal))
        {
            RestartDelaySecondsText = text;
        }
        ValidateForm();
    }

    partial void OnRestartDelaySecondsTextChanged(string value)
    {
        if (TryParseInt(value, out var parsed))
        {
            RestartDelaySeconds = parsed;
        }
        ValidateForm();
    }

    partial void OnScheduledRestartEnabledChanged(bool value)
    {
        OnPropertyChanged(nameof(IsGracefulCommandSelected));
        ValidateForm();
    }

    partial void OnScheduledRestartIntervalHoursChanged(int value)
    {
        var text = value.ToString(CultureInfo.InvariantCulture);
        if (!string.Equals(ScheduledRestartIntervalHoursText, text, StringComparison.Ordinal))
        {
            ScheduledRestartIntervalHoursText = text;
        }
        ValidateForm();
    }

    partial void OnScheduledRestartIntervalHoursTextChanged(string value)
    {
        if (TryParseInt(value, out var parsed))
        {
            ScheduledRestartIntervalHours = parsed;
        }
        ValidateForm();
    }

    partial void OnScheduledRestartMethodChanged(ScheduledRestartMethod value)
    {
        OnPropertyChanged(nameof(IsGracefulCommandSelected));
        ValidateForm();
    }

    partial void OnGracefulShutdownCommandChanged(string? value) => ValidateForm();

    /// <summary>
    /// Loads configuration for editing.
    /// </summary>
    public void LoadFromConfig(ManagedAppConfig config)
    {
        _editingId = config.Id;
        var fileDirectory = Path.GetDirectoryName(config.FilePath);
        _lastAutoWorkingDirectory = string.Equals(config.WorkingDirectory, fileDirectory, StringComparison.OrdinalIgnoreCase)
            ? fileDirectory
            : null;

        DisplayName = config.DisplayName;
        FilePath = config.FilePath;
        Arguments = config.Arguments;
        WorkingDirectory = config.WorkingDirectory;
        UsePowerShellBypass = config.UsePowerShellBypass;
        RestartDelaySeconds = config.RestartDelaySeconds;
        RestartDelaySecondsText = config.RestartDelaySeconds.ToString(CultureInfo.InvariantCulture);
        ScheduledRestartEnabled = config.ScheduledRestartEnabled;
        ScheduledRestartIntervalHours = config.ScheduledRestartIntervalHours;
        ScheduledRestartIntervalHoursText = config.ScheduledRestartIntervalHours.ToString(CultureInfo.InvariantCulture);
        ScheduledRestartMethod = config.ScheduledRestartMethod;
        GracefulShutdownCommand = config.GracefulShutdownCommand;
        UpdateAppType();
        ValidateForm();
    }

    [RelayCommand]
    private void Browse()
    {
        _logger.LogDebug("Browse command invoked");

        var dialog = new Win32OpenFileDialog
        {
            Title = "Select Application or Script",
            Filter = "Supported Files|*.exe;*.ps1;*.bat;*.cmd|" +
                     "Executables (*.exe)|*.exe|" +
                     "PowerShell Scripts (*.ps1)|*.ps1|" +
                     "Batch Files (*.bat;*.cmd)|*.bat;*.cmd|" +
                     "All Files (*.*)|*.*",
            CheckFileExists = true,
            CheckPathExists = true
        };

        if (!string.IsNullOrEmpty(FilePath))
        {
            var directory = Path.GetDirectoryName(FilePath);
            if (!string.IsNullOrEmpty(directory) && Directory.Exists(directory))
            {
                dialog.InitialDirectory = directory;
            }
        }

        if (dialog.ShowDialog() == true)
        {
            FilePath = dialog.FileName;

            // Auto-fill display name if empty
            if (string.IsNullOrWhiteSpace(DisplayName))
            {
                DisplayName = Path.GetFileNameWithoutExtension(dialog.FileName);
            }
        }
    }

    [RelayCommand]
    private void BrowseWorkingDirectory()
    {
        _logger.LogDebug("Browse working directory command invoked");

        var dialog = new Win32OpenFolderDialog
        {
            Title = "Select Working Directory"
        };

        if (!string.IsNullOrEmpty(WorkingDirectory) && Directory.Exists(WorkingDirectory))
        {
            dialog.InitialDirectory = WorkingDirectory;
        }
        else if (!string.IsNullOrEmpty(FilePath))
        {
            var directory = Path.GetDirectoryName(FilePath);
            if (!string.IsNullOrEmpty(directory) && Directory.Exists(directory))
            {
                dialog.InitialDirectory = directory;
            }
        }

        if (dialog.ShowDialog() == true)
        {
            WorkingDirectory = dialog.FolderName;
            _lastAutoWorkingDirectory = null;
        }
    }

    [RelayCommand(CanExecute = nameof(CanSave))]
    private void Save()
    {
        _logger.LogDebug("Save command invoked");

        if (!ValidateForm())
        {
            return;
        }

        var trimmedFilePath = FilePath.Trim();
        var appType = _validationService.ResolveAppType(trimmedFilePath);
        TryParseInt(RestartDelaySecondsText, out var restartDelay);
        var intervalHours = TryParseInt(ScheduledRestartIntervalHoursText, out var parsedInterval)
            ? parsedInterval
            : ScheduledRestartIntervalHours;

        ResultConfig = new ManagedAppConfig
        {
            Id = IsEditMode ? _editingId : Guid.NewGuid(),
            DisplayName = DisplayName.Trim(),
            FilePath = trimmedFilePath,
            Arguments = string.IsNullOrWhiteSpace(Arguments) ? null : Arguments.Trim(),
            WorkingDirectory = WorkingDirectory.Trim(),
            AppType = appType,
            IsPaused = false,
            UsePowerShellBypass = appType == AppType.PowerShell && UsePowerShellBypass,
            RestartDelaySeconds = Math.Clamp(restartDelay,
                ManagedAppConfig.MinRestartDelaySeconds, ManagedAppConfig.MaxRestartDelaySeconds),
            ScheduledRestartEnabled = ScheduledRestartEnabled,
            ScheduledRestartIntervalHours = Math.Clamp(intervalHours,
                ManagedAppConfig.MinScheduledRestartIntervalHours, ManagedAppConfig.MaxScheduledRestartIntervalHours),
            ScheduledRestartMethod = ScheduledRestartMethod,
            GracefulShutdownCommand = string.IsNullOrWhiteSpace(GracefulShutdownCommand)
                ? null
                : GracefulShutdownCommand.Trim(),
            LastStartTime = null,
            LastExitTime = null,
            LastExitCode = null
        };

        _logger.LogInformation("Saved app config: {DisplayName}, Type={AppType}, FilePath={FilePath}",
            ResultConfig.DisplayName, ResultConfig.AppType, ResultConfig.FilePath);

        DialogResult = true;
        CloseRequested?.Invoke(this, true);
    }

    [RelayCommand]
    private void Cancel()
    {
        _logger.LogDebug("Cancel command invoked");
        DialogResult = false;
        CloseRequested?.Invoke(this, false);
    }

    private bool CanSave() => !HasValidationError && !string.IsNullOrWhiteSpace(DisplayName) && !string.IsNullOrWhiteSpace(FilePath);

    private bool ValidateForm()
    {
        // Validate display name
        var nameResult = _validationService.ValidateDisplayName(DisplayName);
        if (!nameResult.IsSuccess)
        {
            return SetValidationError(nameResult.Error);
        }

        // Validate file path
        if (string.IsNullOrWhiteSpace(FilePath))
        {
            return SetValidationError("Please select a file.");
        }

        var fileResult = _validationService.ValidateManagedApp(FilePath.Trim());
        if (!fileResult.IsSuccess)
        {
            return SetValidationError(fileResult.Error);
        }

        // Validate working directory if provided
        if (!string.IsNullOrWhiteSpace(WorkingDirectory))
        {
            var trimmedWorkingDir = WorkingDirectory.Trim();
            if (!Directory.Exists(trimmedWorkingDir))
            {
                return SetValidationError($"Working directory not found: {trimmedWorkingDir}");
            }
        }

        // Validate restart delay from raw text so invalid/empty input cannot silently save a stale int.
        if (!TryParseInt(RestartDelaySecondsText, out var restartDelay) ||
            restartDelay is < ManagedAppConfig.MinRestartDelaySeconds
                or > ManagedAppConfig.MaxRestartDelaySeconds)
        {
            return SetValidationError(
                $"The restart delay must be a whole number between {ManagedAppConfig.MinRestartDelaySeconds} " +
                $"and {ManagedAppConfig.MaxRestartDelaySeconds} seconds.");
        }

        if (ScheduledRestartEnabled)
        {
            if (!TryParseInt(ScheduledRestartIntervalHoursText, out var intervalHours) ||
                intervalHours < ManagedAppConfig.MinScheduledRestartIntervalHours)
            {
                return SetValidationError("The scheduled restart interval must be a whole number of at least 1 hour.");
            }

            if (intervalHours > ManagedAppConfig.MaxScheduledRestartIntervalHours)
            {
                return SetValidationError("The scheduled restart interval cannot exceed 720 hours (30 days).");
            }

            if (ScheduledRestartMethod == ScheduledRestartMethod.GracefulCommand &&
                string.IsNullOrWhiteSpace(GracefulShutdownCommand))
            {
                return SetValidationError("Enter a graceful shutdown command, or choose ForceKill or CtrlCThenY.");
            }
        }

        ValidationError = null;
        HasValidationError = false;
        SaveCommand.NotifyCanExecuteChanged();
        return true;
    }

    private bool SetValidationError(string? message)
    {
        ValidationError = message;
        HasValidationError = true;
        SaveCommand.NotifyCanExecuteChanged();
        return false;
    }

    private static bool TryParseInt(string? text, out int value) =>
        int.TryParse(text?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value);

    private void UpdateAppType()
    {
        if (string.IsNullOrWhiteSpace(FilePath))
        {
            ShowPowerShellBypass = false;
            return;
        }

        var appType = _validationService.ResolveAppType(FilePath);
        ShowPowerShellBypass = appType == AppType.PowerShell;
    }

    private void UpdateWorkingDirectoryFromFilePath()
    {
        if (string.IsNullOrWhiteSpace(FilePath))
        {
            return;
        }

        // Only auto-update if working directory is empty or still matches the previous auto-filled directory.
        if (string.IsNullOrWhiteSpace(WorkingDirectory) ||
            (_lastAutoWorkingDirectory is not null &&
             string.Equals(WorkingDirectory.Trim(), _lastAutoWorkingDirectory, StringComparison.OrdinalIgnoreCase)))
        {
            var directory = Path.GetDirectoryName(FilePath.Trim());
            if (!string.IsNullOrEmpty(directory))
            {
                _lastAutoWorkingDirectory = directory;
                WorkingDirectory = directory;
            }
        }
    }
}
