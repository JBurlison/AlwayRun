using System.IO;
using AlwaysRun.Infrastructure;
using AlwaysRun.Models;
using Microsoft.Extensions.Logging;

namespace AlwaysRun.Services;

/// <summary>
/// Thread-safe coordinator that owns the authoritative application configuration and
/// runtime snapshots for both the desktop UI and the embedded Web UI.
/// </summary>
public sealed class AppCoordinator : IAppCoordinator, IDisposable
{
    private readonly IConfigService _configService;
    private readonly IProcessMonitorService _processMonitor;
    private readonly IAutoStartService _autoStartService;
    private readonly IRecoveryLogService _recoveryLogService;
    private readonly IValidationService _validationService;
    private readonly ILogger<AppCoordinator> _logger;

    private readonly object _stateLock = new();
    private readonly SemaphoreSlim _saveLock = new(1, 1);

    private AppConfiguration _config = AppConfiguration.CreateDefault();
    private readonly List<ManagedAppSnapshot> _apps = [];
    private bool _configLoaded;
    private bool _isInitializing;
    private bool _autoStartEnabled;
    private bool _disposed;

    public AppCoordinator(
        IConfigService configService,
        IProcessMonitorService processMonitor,
        IAutoStartService autoStartService,
        IRecoveryLogService recoveryLogService,
        IValidationService validationService,
        ILogger<AppCoordinator> logger)
    {
        _configService = configService;
        _processMonitor = processMonitor;
        _autoStartService = autoStartService;
        _recoveryLogService = recoveryLogService;
        _validationService = validationService;
        _logger = logger;

        _processMonitor.StatusChanged += OnMonitorStatusChanged;
    }

    public event EventHandler<AppStateSnapshot>? StateChanged;

    public AppStateSnapshot GetSnapshot()
    {
        lock (_stateLock)
        {
            return BuildSnapshotLocked();
        }
    }

    public async Task<Result> InitializeAsync(CancellationToken ct = default)
    {
        lock (_stateLock)
        {
            _isInitializing = true;
            _configLoaded = false;
        }

        try
        {
            _logger.LogInformation("Initializing AppCoordinator");

            var loadedConfig = await _configService.LoadAsync(ct);
            var isAutoStartEnabled = await _autoStartService.IsEnabledAsync(ct);

            if (isAutoStartEnabled)
            {
                var refreshResult = await _autoStartService.SetEnabledAsync(true, ct);
                if (!refreshResult.IsSuccess)
                {
                    _logger.LogWarning("Could not refresh auto-start registration: {Error}", refreshResult.Error);
                }
            }

            lock (_stateLock)
            {
                _config = loadedConfig;
                _autoStartEnabled = isAutoStartEnabled;
                _configLoaded = true;
                _apps.Clear();
                foreach (var app in loadedConfig.Apps)
                {
                    _apps.Add(FromConfig(app));
                }
            }

            await _processMonitor.InitializeAsync(loadedConfig.Apps, ct);

            if (loadedConfig.AutoRestartPaused)
            {
                await _processMonitor.SetAutoRestartPausedAsync(true, ct);
            }
            else
            {
                await _processMonitor.StartAllAsync(ct);
            }

            NotifyStateChanged();
            _logger.LogInformation("AppCoordinator initialized with {AppCount} apps", loadedConfig.Apps.Count);
            return Result.Success();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Error initializing AppCoordinator");
            return Result.Failure(ex.Message);
        }
        finally
        {
            lock (_stateLock)
            {
                _isInitializing = false;
            }
        }
    }

    public async Task<Result<ManagedAppSnapshot>> AddAppAsync(ManagedAppConfig config, CancellationToken ct = default)
    {
        var validation = ValidateAndNormalizeApp(config, isNew: true, existing: null);
        if (!validation.IsSuccess || validation.Value is null)
        {
            return Result<ManagedAppSnapshot>.Failure(validation.Error ?? "Invalid application configuration.");
        }

        var normalized = validation.Value;
        var snapshot = FromConfig(normalized);

        lock (_stateLock)
        {
            _apps.Add(snapshot);
        }

        await _processMonitor.UpdateAppAsync(normalized, ct);
        await PersistConfigAsync(ct);
        NotifyStateChanged();

        if (!normalized.IsPaused)
        {
            await _processMonitor.StartAsync(normalized.Id, ct);
        }

        var latest = GetAppSnapshot(normalized.Id) ?? snapshot;
        _logger.LogInformation("Added managed app: {DisplayName} ({AppId})", latest.DisplayName, latest.Id);
        return Result<ManagedAppSnapshot>.Success(latest);
    }

    public async Task<Result<ManagedAppSnapshot>> UpdateAppAsync(ManagedAppConfig config, CancellationToken ct = default)
    {
        ManagedAppSnapshot? existing;
        lock (_stateLock)
        {
            existing = _apps.FirstOrDefault(a => a.Id == config.Id);
        }

        if (existing is null)
        {
            return Result<ManagedAppSnapshot>.Failure($"Application not found: {config.Id}");
        }

        var validation = ValidateAndNormalizeApp(config, isNew: false, existing: existing);
        if (!validation.IsSuccess || validation.Value is null)
        {
            return Result<ManagedAppSnapshot>.Failure(validation.Error ?? "Invalid application configuration.");
        }

        var normalized = validation.Value;
        ManagedAppSnapshot updated;
        lock (_stateLock)
        {
            var idx = _apps.FindIndex(a => a.Id == normalized.Id);
            if (idx < 0)
            {
                return Result<ManagedAppSnapshot>.Failure($"Application not found: {config.Id}");
            }

            var current = _apps[idx];
            updated = current with
            {
                DisplayName = normalized.DisplayName,
                FilePath = normalized.FilePath,
                AppType = normalized.AppType,
                Arguments = normalized.Arguments,
                WorkingDirectory = normalized.WorkingDirectory,
                UsePowerShellBypass = normalized.UsePowerShellBypass,
                RestartDelaySeconds = normalized.RestartDelaySeconds,
                ScheduledRestartEnabled = normalized.ScheduledRestartEnabled,
                ScheduledRestartIntervalHours = normalized.ScheduledRestartIntervalHours,
                ScheduledRestartMethod = normalized.ScheduledRestartMethod,
                GracefulShutdownCommand = normalized.GracefulShutdownCommand
            };
            _apps[idx] = updated;
        }

        await _processMonitor.UpdateAppAsync(updated.ToConfig(), ct);
        await PersistConfigAsync(ct);
        NotifyStateChanged();

        _logger.LogInformation("Updated managed app: {DisplayName} ({AppId})", updated.DisplayName, updated.Id);
        return Result<ManagedAppSnapshot>.Success(updated);
    }

    public async Task<Result> RemoveAppAsync(Guid appId, CancellationToken ct = default)
    {
        ManagedAppSnapshot? existing;
        lock (_stateLock)
        {
            existing = _apps.FirstOrDefault(a => a.Id == appId);
        }

        if (existing is null)
        {
            return Result.Failure($"Application not found: {appId}");
        }

        _logger.LogInformation("Removing managed app: {DisplayName} ({AppId})", existing.DisplayName, appId);

        await _processMonitor.RemoveAppAsync(appId, ct);

        lock (_stateLock)
        {
            _apps.RemoveAll(a => a.Id == appId);
        }

        await PersistConfigAsync(ct);
        await _recoveryLogService.ClearHistoryAsync(appId, ct);
        NotifyStateChanged();

        return Result.Success();
    }

    public async Task<Result> StartAppAsync(Guid appId, CancellationToken ct = default)
    {
        if (GetAppSnapshot(appId) is null)
        {
            return Result.Failure($"Application not found: {appId}");
        }

        await _processMonitor.StartAsync(appId, ct);
        return Result.Success();
    }

    public async Task<Result> StopAppAsync(Guid appId, CancellationToken ct = default)
    {
        if (GetAppSnapshot(appId) is null)
        {
            return Result.Failure($"Application not found: {appId}");
        }

        await _processMonitor.StopAsync(appId, ct);
        return Result.Success();
    }

    public async Task<Result> PauseAppAsync(Guid appId, CancellationToken ct = default)
    {
        lock (_stateLock)
        {
            var idx = _apps.FindIndex(a => a.Id == appId);
            if (idx < 0)
            {
                return Result.Failure($"Application not found: {appId}");
            }

            _apps[idx] = _apps[idx] with { IsPaused = true };
        }

        await _processMonitor.PauseAsync(appId, ct);
        await PersistConfigAsync(ct);
        NotifyStateChanged();
        return Result.Success();
    }

    public async Task<Result> ResumeAppAsync(Guid appId, CancellationToken ct = default)
    {
        lock (_stateLock)
        {
            var idx = _apps.FindIndex(a => a.Id == appId);
            if (idx < 0)
            {
                return Result.Failure($"Application not found: {appId}");
            }

            _apps[idx] = _apps[idx] with { IsPaused = false };
        }

        await _processMonitor.ResumeAsync(appId, ct);
        await PersistConfigAsync(ct);
        NotifyStateChanged();
        return Result.Success();
    }

    public Task StartAllAsync(CancellationToken ct = default) => _processMonitor.StartAllAsync(ct);

    public Task StopAllAsync(CancellationToken ct = default) => _processMonitor.StopAllAsync(ct);

    public async Task PauseAllAsync(CancellationToken ct = default)
    {
        List<Guid> toPause;
        lock (_stateLock)
        {
            if (_isInitializing || !_configLoaded)
            {
                return;
            }

            toPause = [];
            for (var i = 0; i < _apps.Count; i++)
            {
                if (!_apps[i].IsPaused)
                {
                    _apps[i] = _apps[i] with { IsPaused = true };
                    toPause.Add(_apps[i].Id);
                }
            }
        }

        foreach (var id in toPause)
        {
            await _processMonitor.PauseAsync(id, ct);
        }

        await PersistConfigAsync(ct);
        NotifyStateChanged();
    }

    public async Task ResumeAllAsync(CancellationToken ct = default)
    {
        List<Guid> toResume;
        lock (_stateLock)
        {
            if (_isInitializing || !_configLoaded)
            {
                return;
            }

            toResume = [];
            for (var i = 0; i < _apps.Count; i++)
            {
                if (_apps[i].IsPaused)
                {
                    _apps[i] = _apps[i] with { IsPaused = false };
                    toResume.Add(_apps[i].Id);
                }
            }
        }

        foreach (var id in toResume)
        {
            await _processMonitor.ResumeAsync(id, ct);
        }

        await PersistConfigAsync(ct);
        NotifyStateChanged();
    }

    public async Task<Result> SetAutoRestartPausedAsync(bool paused, CancellationToken ct = default)
    {
        lock (_stateLock)
        {
            _config = _config with { AutoRestartPaused = paused };
        }

        await _processMonitor.SetAutoRestartPausedAsync(paused, ct);
        await PersistConfigAsync(ct);
        NotifyStateChanged();
        return Result.Success();
    }

    public async Task<Result> SetExitOnCloseAsync(bool exitOnClose, CancellationToken ct = default)
    {
        lock (_stateLock)
        {
            _config = _config with { ExitOnClose = exitOnClose };
        }

        await PersistConfigAsync(ct);
        NotifyStateChanged();
        return Result.Success();
    }

    public async Task<Result> SetAutoStartEnabledAsync(bool enabled, CancellationToken ct = default)
    {
        var result = await _autoStartService.SetEnabledAsync(enabled, ct);
        if (!result.IsSuccess)
        {
            return result;
        }

        lock (_stateLock)
        {
            _autoStartEnabled = enabled;
            _config = _config with { AutoStartEnabled = enabled };
        }

        await PersistConfigAsync(ct);
        NotifyStateChanged();
        return Result.Success();
    }

    public async Task<Result> SetWebUiSettingsAsync(
        bool enabled,
        int port,
        IReadOnlyList<string> bindAddresses,
        bool mcpEnabled = true,
        CancellationToken ct = default)
    {
        if (port is < AppConfiguration.MinWebUiPort or > AppConfiguration.MaxWebUiPort)
        {
            return Result.Failure(
                $"Web UI port must be between {AppConfiguration.MinWebUiPort} and {AppConfiguration.MaxWebUiPort}.");
        }

        var validatedAddresses = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var raw in bindAddresses)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            if (!InternalNetworkGuard.TryParseAllowedBindIp(raw, out var ip) || ip is null)
            {
                return Result.Failure(
                    $"'{raw.Trim()}' is not an allowed internal IP address. Only loopback (127.0.0.1) and private LAN IPs (10.x, 172.16-31.x, 192.168.x, 100.64-127.x) are permitted.");
            }

            var canonical = ip.ToString();
            if (seen.Add(canonical))
            {
                validatedAddresses.Add(canonical);
            }
        }

        lock (_stateLock)
        {
            _config = _config with
            {
                WebUiEnabled = enabled,
                McpEnabled = mcpEnabled,
                WebUiPort = port,
                WebUiBindAddresses = validatedAddresses
            };
        }

        await PersistConfigAsync(ct);
        NotifyStateChanged();
        return Result.Success();
    }

    public ValueTask<IReadOnlyList<RecoveryEvent>> GetHistoryAsync(
        Guid appId,
        int maxEntries = 500,
        CancellationToken ct = default) =>
        _recoveryLogService.GetHistoryAsync(appId, maxEntries, ct);

    public ValueTask ClearHistoryAsync(Guid appId, CancellationToken ct = default) =>
        _recoveryLogService.ClearHistoryAsync(appId, ct);

    public Task ShutdownAsync(CancellationToken ct = default) =>
        _processMonitor.StopAllAsync(ct);

    private ManagedAppSnapshot? GetAppSnapshot(Guid appId)
    {
        lock (_stateLock)
        {
            return _apps.FirstOrDefault(a => a.Id == appId);
        }
    }

    private Result<ManagedAppConfig> ValidateAndNormalizeApp(
        ManagedAppConfig input,
        bool isNew,
        ManagedAppSnapshot? existing)
    {
        var nameResult = _validationService.ValidateDisplayName(input.DisplayName);
        if (!nameResult.IsSuccess)
        {
            return Result<ManagedAppConfig>.Failure(nameResult.Error ?? "Invalid display name.");
        }

        var trimmedFilePath = input.FilePath?.Trim() ?? string.Empty;
        var fileResult = _validationService.ValidateManagedApp(trimmedFilePath);
        if (!fileResult.IsSuccess)
        {
            return Result<ManagedAppConfig>.Failure(fileResult.Error ?? "Invalid file path.");
        }

        var workingDir = input.WorkingDirectory?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(workingDir))
        {
            workingDir = Path.GetDirectoryName(trimmedFilePath) ?? string.Empty;
        }
        else if (!Directory.Exists(workingDir))
        {
            return Result<ManagedAppConfig>.Failure($"Working directory not found: {workingDir}");
        }

        if (input.RestartDelaySeconds is < ManagedAppConfig.MinRestartDelaySeconds
            or > ManagedAppConfig.MaxRestartDelaySeconds)
        {
            return Result<ManagedAppConfig>.Failure(
                $"The restart delay must be between {ManagedAppConfig.MinRestartDelaySeconds} and {ManagedAppConfig.MaxRestartDelaySeconds} seconds.");
        }

        if (input.ScheduledRestartEnabled)
        {
            if (input.ScheduledRestartIntervalHours is < ManagedAppConfig.MinScheduledRestartIntervalHours
                or > ManagedAppConfig.MaxScheduledRestartIntervalHours)
            {
                return Result<ManagedAppConfig>.Failure(
                    $"The scheduled restart interval must be between {ManagedAppConfig.MinScheduledRestartIntervalHours} and {ManagedAppConfig.MaxScheduledRestartIntervalHours} hours.");
            }

            if (input.ScheduledRestartMethod == ScheduledRestartMethod.GracefulCommand &&
                string.IsNullOrWhiteSpace(input.GracefulShutdownCommand))
            {
                return Result<ManagedAppConfig>.Failure(
                    "Enter a graceful shutdown command, or choose ForceKill or CtrlCThenY.");
            }
        }

        var appType = _validationService.ResolveAppType(trimmedFilePath);
        var id = isNew
            ? (input.Id == Guid.Empty ? Guid.NewGuid() : input.Id)
            : existing!.Id;

        var normalized = new ManagedAppConfig
        {
            Id = id,
            DisplayName = input.DisplayName.Trim(),
            FilePath = trimmedFilePath,
            AppType = appType,
            Arguments = string.IsNullOrWhiteSpace(input.Arguments) ? null : input.Arguments.Trim(),
            WorkingDirectory = workingDir,
            IsPaused = isNew ? input.IsPaused : existing!.IsPaused,
            UsePowerShellBypass = appType == AppType.PowerShell && input.UsePowerShellBypass,
            RestartDelaySeconds = input.RestartDelaySeconds,
            ScheduledRestartEnabled = input.ScheduledRestartEnabled,
            ScheduledRestartIntervalHours = Math.Clamp(input.ScheduledRestartIntervalHours,
                ManagedAppConfig.MinScheduledRestartIntervalHours, ManagedAppConfig.MaxScheduledRestartIntervalHours),
            ScheduledRestartMethod = input.ScheduledRestartMethod,
            GracefulShutdownCommand = string.IsNullOrWhiteSpace(input.GracefulShutdownCommand)
                ? null
                : input.GracefulShutdownCommand.Trim(),
            LastStartTime = isNew ? null : existing!.LastStartTime,
            LastExitTime = isNew ? null : existing!.LastExitTime,
            LastExitCode = isNew ? null : existing!.LastExitCode
        };

        return Result<ManagedAppConfig>.Success(normalized);
    }

    private void OnMonitorStatusChanged(object? sender, AppStatusChangedEventArgs e)
    {
        AppStateSnapshot? snapshot = null;
        lock (_stateLock)
        {
            var idx = _apps.FindIndex(a => a.Id == e.AppId);
            if (idx < 0)
            {
                return;
            }

            var current = _apps[idx];
            _apps[idx] = current with
            {
                Status = e.Status,
                LastStartTime = e.LastStartTime ?? current.LastStartTime,
                LastExitTime = e.LastExitTime ?? current.LastExitTime,
                LastExitCode = e.LastExitCode ?? current.LastExitCode,
                ErrorMessage = e.Error
            };

            snapshot = BuildSnapshotLocked();
        }

        if (snapshot is not null)
        {
            StateChanged?.Invoke(this, snapshot);
        }
    }

    private async Task PersistConfigAsync(CancellationToken ct)
    {
        await _saveLock.WaitAsync(ct);
        try
        {
            AppConfiguration toSave;
            lock (_stateLock)
            {
                if (!_configLoaded)
                {
                    _logger.LogWarning("Skipping configuration save because initial load did not succeed");
                    return;
                }

                toSave = _config with
                {
                    Apps = _apps.Select(a => a.ToConfig()).ToList(),
                    AutoStartEnabled = _autoStartEnabled
                };
                _config = toSave;
            }

            await _configService.SaveAsync(toSave, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Failed to save configuration");
        }
        finally
        {
            _saveLock.Release();
        }
    }

    private AppStateSnapshot BuildSnapshotLocked() => new()
    {
        MachineName = Environment.MachineName,
        ConfigLoaded = _configLoaded,
        AutoStartEnabled = _autoStartEnabled,
        ExitOnClose = _config.ExitOnClose,
        AutoRestartPaused = _config.AutoRestartPaused,
        WebUiEnabled = _config.WebUiEnabled,
        McpEnabled = _config.McpEnabled,
        WebUiPort = _config.WebUiPort,
        WebUiBindAddresses = _config.WebUiBindAddresses.ToList(),
        Apps = _apps.ToList()
    };

    private void NotifyStateChanged()
    {
        AppStateSnapshot snapshot;
        lock (_stateLock)
        {
            snapshot = BuildSnapshotLocked();
        }

        StateChanged?.Invoke(this, snapshot);
    }

    private static ManagedAppSnapshot FromConfig(ManagedAppConfig config) => new()
    {
        Id = config.Id,
        DisplayName = config.DisplayName,
        FilePath = config.FilePath,
        AppType = config.AppType,
        Arguments = config.Arguments,
        WorkingDirectory = config.WorkingDirectory,
        IsPaused = config.IsPaused,
        UsePowerShellBypass = config.UsePowerShellBypass,
        RestartDelaySeconds = config.RestartDelaySeconds,
        ScheduledRestartEnabled = config.ScheduledRestartEnabled,
        ScheduledRestartIntervalHours = config.ScheduledRestartIntervalHours,
        ScheduledRestartMethod = config.ScheduledRestartMethod,
        GracefulShutdownCommand = config.GracefulShutdownCommand,
        Status = config.IsPaused ? AppStatus.Paused : AppStatus.Stopped,
        LastStartTime = config.LastStartTime,
        LastExitTime = config.LastExitTime,
        LastExitCode = config.LastExitCode
    };

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _processMonitor.StatusChanged -= OnMonitorStatusChanged;
        _saveLock.Dispose();
    }
}
