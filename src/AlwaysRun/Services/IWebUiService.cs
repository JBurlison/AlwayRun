namespace AlwaysRun.Services;

/// <summary>
/// Manages the embedded internal-network Web UI HTTP server.
/// </summary>
public interface IWebUiService : IDisposable
{
    /// <summary>
    /// Gets whether the Web UI HTTP listener is currently running.
    /// </summary>
    bool IsRunning { get; }

    /// <summary>
    /// Gets the active internal URLs the Web UI is listening on.
    /// </summary>
    IReadOnlyList<string> ListeningUrls { get; }

    /// <summary>
    /// Gets the active internal MCP Streamable HTTP endpoint URLs (<c>/mcp</c>), or empty if disabled/stopped.
    /// </summary>
    IReadOnlyList<string> McpEndpoints { get; }

    /// <summary>
    /// Gets the last startup or bind error message, if any.
    /// </summary>
    string? LastError { get; }

    /// <summary>
    /// Raised when the listener starts, stops, or encounters an error.
    /// </summary>
    event EventHandler? StatusChanged;

    /// <summary>
    /// Starts or restarts the Web UI according to the supplied settings.
    /// </summary>
    Task ReconfigureAsync(bool enabled, int port, IReadOnlyList<string> bindAddresses, CancellationToken ct = default);

    /// <summary>
    /// Stops the Web UI server and disconnects active clients.
    /// </summary>
    Task StopAsync();
}
