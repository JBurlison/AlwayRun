namespace AlwaysRun.Models;

/// <summary>
/// Root configuration record for JSON persistence.
/// </summary>
public record AppConfiguration
{
    public const int CurrentSchemaVersion = 2;
    public const int DefaultWebUiPort = 5080;
    public const int MinWebUiPort = 1;
    public const int MaxWebUiPort = 65535;

    public int SchemaVersion { get; init; } = CurrentSchemaVersion;
    public List<ManagedAppConfig> Apps { get; init; } = [];
    public bool AutoStartEnabled { get; init; } = true;
    public bool ExitOnClose { get; init; } = false;
    public bool AutoRestartPaused { get; init; } = false;

    /// <summary>
    /// Enables the embedded internal-network Web UI server.
    /// </summary>
    public bool WebUiEnabled { get; init; } = true;

    /// <summary>
    /// Enables the Model Context Protocol (MCP) Streamable HTTP endpoint at /mcp
    /// on the same internal-only Web UI listener.
    /// </summary>
    public bool McpEnabled { get; init; } = true;

    /// <summary>
    /// TCP port the embedded Web UI listens on (default: 5080).
    /// </summary>
    public int WebUiPort { get; init; } = DefaultWebUiPort;

    /// <summary>
    /// Optional explicit internal IP addresses to bind (for example ["127.0.0.1", "10.0.0.166"]).
    /// When empty, AlwaysRun binds automatically to 127.0.0.1 and active local private IPv4 addresses.
    /// Public/WAN addresses and wildcards are never permitted.
    /// </summary>
    public List<string> WebUiBindAddresses { get; init; } = [];

    /// <summary>
    /// Creates a default configuration.
    /// </summary>
    public static AppConfiguration CreateDefault() => new()
    {
        SchemaVersion = CurrentSchemaVersion,
        Apps = [],
        AutoStartEnabled = true,
        ExitOnClose = false,
        AutoRestartPaused = false,
        WebUiEnabled = true,
        McpEnabled = true,
        WebUiPort = DefaultWebUiPort,
        WebUiBindAddresses = []
    };
}
