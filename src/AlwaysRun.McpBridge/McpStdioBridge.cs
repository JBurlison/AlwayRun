using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace AlwaysRun.McpBridge;

/// <summary>
/// Bridges newline-delimited MCP JSON-RPC 2.0 stdio streams (used by Claude Desktop
/// and other local desktop clients) to AlwaysRun's Streamable HTTP <c>/mcp</c> endpoint.
/// </summary>
public sealed class McpStdioBridge
{
    private readonly Uri _endpoint;
    private readonly HttpClient _httpClient;
    private readonly TextReader _input;
    private readonly TextWriter _output;
    private readonly TextWriter _error;
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    private string? _sessionId;
    private string? _protocolVersion;

    public McpStdioBridge(
        Uri endpoint,
        HttpClient httpClient,
        TextReader input,
        TextWriter output,
        TextWriter error)
    {
        _endpoint = endpoint;
        _httpClient = httpClient;
        _input = input;
        _output = output;
        _error = error;
    }

    /// <summary>
    /// Resolves and normalizes the MCP HTTP endpoint URL from CLI arguments or environment.
    /// </summary>
    public static bool TryResolveEndpoint(string[] args, string? envUrl, out Uri? endpoint, out string? error)
    {
        endpoint = null;
        error = null;

        string? raw = null;
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg is "--url" or "-u")
            {
                if (i + 1 >= args.Length)
                {
                    error = "Missing value after --url.";
                    return false;
                }
                raw = args[++i];
            }
            else if (arg.StartsWith("--url=", StringComparison.OrdinalIgnoreCase))
            {
                raw = arg["--url=".Length..];
            }
            else if (!arg.StartsWith('-'))
            {
                raw = arg;
            }
        }

        if (string.IsNullOrWhiteSpace(raw))
        {
            raw = string.IsNullOrWhiteSpace(envUrl)
                ? "http://127.0.0.1:5080/mcp"
                : envUrl.Trim();
        }
        else
        {
            raw = raw.Trim();
        }

        if (!raw.Contains("://", StringComparison.Ordinal))
        {
            raw = "http://" + raw;
        }

        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https"))
        {
            error = $"Invalid AlwaysRun MCP URL: '{raw}'. Expected http://<host>:<port>/mcp.";
            return false;
        }

        if (string.IsNullOrEmpty(uri.AbsolutePath) || uri.AbsolutePath == "/")
        {
            var builder = new UriBuilder(uri) { Path = "/mcp" };
            uri = builder.Uri;
        }

        endpoint = uri;
        return true;
    }

    /// <summary>
    /// Reads newline-delimited JSON-RPC frames from stdin and forwards them to AlwaysRun
    /// until EOF or cancellation.
    /// </summary>
    public async Task RunAsync(CancellationToken ct = default)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var line = await _input.ReadLineAsync(ct);
                if (line is null)
                {
                    break;
                }

                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                await ProcessLineAsync(line, ct);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
        finally
        {
            await CloseSessionBestEffortAsync();
            _writeLock.Dispose();
        }
    }

    private async Task ProcessLineAsync(string line, CancellationToken ct)
    {
        JsonElement? requestId = null;
        var hasId = false;

        try
        {
            using var doc = JsonDocument.Parse(line);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("id", out var idEl) &&
                idEl.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
            {
                hasId = true;
                requestId = idEl.Clone();
            }
        }
        catch (JsonException ex)
        {
            await _error.WriteLineAsync($"[AlwaysRun.McpBridge] Ignoring invalid JSON on stdin: {ex.Message}");
            await WriteJsonRpcErrorAsync(null, -32700, $"Parse error: {ex.Message}", ct);
            return;
        }

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, _endpoint)
            {
                Content = new StringContent(line, Encoding.UTF8, "application/json")
            };
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));

            if (!string.IsNullOrEmpty(_sessionId))
            {
                req.Headers.TryAddWithoutValidation("MCP-Session-Id", _sessionId);
            }

            if (!string.IsNullOrEmpty(_protocolVersion))
            {
                req.Headers.TryAddWithoutValidation("MCP-Protocol-Version", _protocolVersion);
            }

            using var resp = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);

            if (resp.Headers.TryGetValues("MCP-Session-Id", out var sessionValues))
            {
                var sid = sessionValues.FirstOrDefault();
                if (!string.IsNullOrWhiteSpace(sid))
                {
                    _sessionId = sid;
                }
            }

            if (resp.Headers.TryGetValues("MCP-Protocol-Version", out var versionValues))
            {
                var ver = versionValues.FirstOrDefault();
                if (!string.IsNullOrWhiteSpace(ver))
                {
                    _protocolVersion = ver;
                }
            }

            // Notifications (202 Accepted / 204 No Content) produce no stdout frame.
            if ((int)resp.StatusCode is 202 or 204)
            {
                return;
            }

            var mediaType = resp.Content.Headers.ContentType?.MediaType ?? string.Empty;

            if (!resp.IsSuccessStatusCode)
            {
                var errorBody = await resp.Content.ReadAsStringAsync(ct);
                await _error.WriteLineAsync(
                    $"[AlwaysRun.McpBridge] HTTP {(int)resp.StatusCode} from {_endpoint}: {errorBody}");

                if (hasId)
                {
                    // Forward server JSON-RPC error verbatim if already well-formed JSON-RPC.
                    if (TryNormalizeSingleLineJson(errorBody, out var compact) &&
                        errorBody.Contains("\"jsonrpc\"", StringComparison.Ordinal))
                    {
                        await WriteLineAsync(compact!, ct);
                    }
                    else
                    {
                        var detail = string.IsNullOrWhiteSpace(errorBody)
                            ? $"HTTP {(int)resp.StatusCode} {resp.ReasonPhrase}"
                            : $"HTTP {(int)resp.StatusCode}: {errorBody}";
                        await WriteJsonRpcErrorAsync(requestId, -32000, detail, ct);
                    }
                }
                return;
            }

            if (string.Equals(mediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase))
            {
                await ForwardSseStreamAsync(resp, ct);
                return;
            }

            var responseBody = await resp.Content.ReadAsStringAsync(ct);
            if (string.IsNullOrWhiteSpace(responseBody))
            {
                return;
            }

            if (TryNormalizeSingleLineJson(responseBody, out var normalized))
            {
                await WriteLineAsync(normalized!, ct);
            }
            else if (hasId)
            {
                await WriteJsonRpcErrorAsync(requestId, -32603, "AlwaysRun MCP server returned malformed JSON.", ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            await _error.WriteLineAsync($"[AlwaysRun.McpBridge] Request to {_endpoint} failed: {ex.Message}");
            if (hasId)
            {
                await WriteJsonRpcErrorAsync(
                    requestId,
                    -32000,
                    $"Could not reach AlwaysRun MCP server at {_endpoint}: {ex.Message}",
                    ct);
            }
        }
    }

    private async Task ForwardSseStreamAsync(HttpResponseMessage response, CancellationToken ct)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var dataBuffer = new StringBuilder();

        while (!ct.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(ct);
            if (line is null)
            {
                break;
            }

            if (line.Length == 0)
            {
                if (dataBuffer.Length > 0)
                {
                    var payload = dataBuffer.ToString();
                    dataBuffer.Clear();
                    if (TryNormalizeSingleLineJson(payload, out var normalized))
                    {
                        await WriteLineAsync(normalized!, ct);
                    }
                }
                continue;
            }

            if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                var part = line.Length > 5 && line[5] == ' ' ? line[6..] : line[5..];
                if (dataBuffer.Length > 0)
                {
                    dataBuffer.Append('\n');
                }
                dataBuffer.Append(part);
            }
        }

        if (dataBuffer.Length > 0 && TryNormalizeSingleLineJson(dataBuffer.ToString(), out var trailing))
        {
            await WriteLineAsync(trailing!, ct);
        }
    }

    private async Task CloseSessionBestEffortAsync()
    {
        if (string.IsNullOrEmpty(_sessionId))
        {
            return;
        }

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            using var req = new HttpRequestMessage(HttpMethod.Delete, _endpoint);
            req.Headers.TryAddWithoutValidation("MCP-Session-Id", _sessionId);
            using var _ = await _httpClient.SendAsync(req, cts.Token);
        }
        catch
        {
            // Best-effort cleanup on shutdown.
        }
    }

    private async Task WriteJsonRpcErrorAsync(JsonElement? id, int code, string message, CancellationToken ct)
    {
        object? idValue = id.HasValue ? id.Value : null;
        var payload = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = idValue,
            error = new { code, message }
        });
        await WriteLineAsync(payload, ct);
    }

    private async Task WriteLineAsync(string line, CancellationToken ct)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            await _output.WriteLineAsync(line);
            await _output.FlushAsync(ct);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private static bool TryNormalizeSingleLineJson(string json, out string? singleLine)
    {
        singleLine = null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            singleLine = JsonSerializer.Serialize(doc.RootElement);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
