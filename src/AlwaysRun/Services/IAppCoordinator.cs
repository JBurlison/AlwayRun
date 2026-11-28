using AlwaysRun.Infrastructure;
using AlwaysRun.Models;

namespace AlwaysRun.Services;

/// <summary>
/// Immutable runtime + configuration snapshot of a managed application,
/// shared by both the WPF desktop UI and the embedded Web UI.
/// </summary>
public sealed record ManagedAppSnapshot
{
    public required Guid Id { get; init; }
    public required string DisplayName { get; init; }
    public required string FilePath { get; init; }
    public required AppType AppType { get; init; }
    public string? Arguments { get; init; }
    public required string WorkingDirectory { get; init; }
    public bool IsPaused { get; init; }
    public bool UsePowerShellBypass { get; init; }
    public int RestartDelaySeconds { get; init; }
    public bool ScheduledRestartEnabled { get; init; }
    public int ScheduledRestartIntervalHours { get; init; }
    public ScheduledRestartMethod ScheduledRestartMethod { get; init; }
    public string? GracefulShutdownCommand { get; init; }
    public AppStatus Status { get; init; }
    public DateTimeOffset? LastStartTime { get; init; }
    public DateTimeOffset? LastExitTime { get; init; }
    public int? LastExitCode { get; init; }
    public string? ErrorMessage { get; init; }

    public ManagedAppConfig ToConfig() => new()
    {
        Id = Id,
        DisplayName = DisplayName,
        FilePath = FilePath,
        AppType = AppType,
        Arguments = Arguments,
        WorkingDirectory = WorkingDirectory,
        IsPaused = IsPaused,
        UsePowerShellBypass = UsePowerShellBypass,
        RestartDelaySeconds = RestartDelaySeconds,
        ScheduledRestartEnabled = ScheduledRestartEnabled,
        ScheduledRestartIntervalHours = ScheduledRestartIntervalHours,
        ScheduledRestartMethod = ScheduledRestartMethod,
        GracefulShutdownCommand = GracefulShutdownCommand,
        LastStartTime = LastStartTime,
        LastExitTime = LastExitTime,
        LastExitCode = LastExitCode
    };
}

/// <summary>
/// Complete application state snapshot shared across desktop and remote web clients.
/// </summary>
public sealed record AppStateSnapshot
{
    public required string MachineName { get; init; }
    public required bool ConfigLoaded { get; init; }
    public required bool AutoStartEnabled { get; init; }
    public required bool ExitOnClose { get; init; }
    public required bool AutoRestartPaused { get; init; }
    public required bool WebUiEnabled { get; init; }
    public required bool McpEnabled { get; init; }
    public required int WebUiPort { get; init; }
    public required IReadOnlyList<string> WebUiBindAddresses { get; init; }
    public required IReadOnlyList<ManagedAppSnapshot> Apps { get; init; }
}

/// <summary>
/// Single authoritative coordinator synchronizing configuration, process monitoring,
/// recovery history, and settings across both the WPF UI and the remote Web UI.
/// </summary>
public interface IAppCoordinator
{
    /// <summary>
    /// Raised whenever the application list, any app status, or any setting changes.
    /// </summary>
    event EventHandler<AppStateSnapshot>? StateChanged;

    /// <summary>
    /// Gets an immutable snapshot of the current application state.
    /// </summary>
    AppStateSnapshot GetSnapshot();

    /// <summary>
    /// Loads configuration, initializes monitoring, and starts non-paused applications.
    /// </summary>
    Task<Result> InitializeAsync(CancellationToken ct = default);

    Task<Result<ManagedAppSnapshot>> AddAppAsync(ManagedAppConfig config, CancellationToken ct = default);
    Task<Result<ManagedAppSnapshot>> UpdateAppAsync(ManagedAppConfig config, CancellationToken ct = default);
    Task<Result> RemoveAppAsync(Guid appId, CancellationToken ct = default);

    Task<Result> StartAppAsync(Guid appId, CancellationToken ct = default);
    Task<Result> StopAppAsync(Guid appId, CancellationToken ct = default);
    Task<Result> PauseAppAsync(Guid appId, CancellationToken ct = default);
    Task<Result> ResumeAppAsync(Guid appId, CancellationToken ct = default);

    Task StartAllAsync(CancellationToken ct = default);
    Task StopAllAsync(CancellationToken ct = default);
    Task PauseAllAsync(CancellationToken ct = default);
    Task ResumeAllAsync(CancellationToken ct = default);

    Task<Result> SetAutoRestartPausedAsync(bool paused, CancellationToken ct = default);
    Task<Result> SetExitOnCloseAsync(bool exitOnClose, CancellationToken ct = default);
    Task<Result> SetAutoStartEnabledAsync(bool enabled, CancellationToken ct = default);
    Task<Result> SetWebUiSettingsAsync(bool enabled, int port, IReadOnlyList<string> bindAddresses, bool mcpEnabled = true, CancellationToken ct = default);

    ValueTask<IReadOnlyList<RecoveryEvent>> GetHistoryAsync(Guid appId, int maxEntries = 500, CancellationToken ct = default);
    ValueTask ClearHistoryAsync(Guid appId, CancellationToken ct = default);

    Task ShutdownAsync(CancellationToken ct = default);
}
