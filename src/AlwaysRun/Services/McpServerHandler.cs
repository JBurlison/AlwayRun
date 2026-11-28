using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using AlwaysRun.Infrastructure;
using AlwaysRun.Models;
using Microsoft.Extensions.Logging;

namespace AlwaysRun.Services;

/// <summary>
/// Implements a Model Context Protocol (MCP) Streamable HTTP server (<c>/mcp</c>)
/// exposing AlwaysRun process management tools and live read-only resources.
/// </summary>
internal sealed class McpServerHandler : IDisposable
{
    private const string LatestProtocolVersion = "2025-06-18";
    private static readonly string[] SupportedProtocolVersions = ["2025-06-18", "2025-03-26", "2024-11-05"];
    private const int MaxRequestBodyBytes = 128 * 1024;
    private static readonly TimeSpan SseKeepAliveInterval = TimeSpan.FromSeconds(20);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    private static readonly JsonSerializerOptions PrettyJsonOptions = new(JsonOptions)
    {
        WriteIndented = true
    };

    private readonly IAppCoordinator _coordinator;
    private readonly Func<IReadOnlyList<string>> _getListeningUrls;
    private readonly Func<string?, bool, BrowseResult> _browseFiles;
    private readonly ILogger _logger;
    private readonly ConcurrentDictionary<string, byte> _sessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Guid, Channel<string>> _sseClients = new();
    private bool _disposed;

    public McpServerHandler(
        IAppCoordinator coordinator,
        Func<IReadOnlyList<string>> getListeningUrls,
        Func<string?, bool, BrowseResult> browseFiles,
        ILogger logger)
    {
        _coordinator = coordinator;
        _getListeningUrls = getListeningUrls;
        _browseFiles = browseFiles;
        _logger = logger;

        _coordinator.StateChanged += OnCoordinatorStateChanged;
    }

    public async Task HandleHttpAsync(HttpListenerContext context, CancellationToken ct)
    {
        var request = context.Request;
        var response = context.Response;

        if (!_coordinator.GetSnapshot().McpEnabled)
        {
            await WriteJsonAsync(response, HttpStatusCode.NotFound, new { error = "MCP server is disabled." }, ct);
            return;
        }

        var method = request.HttpMethod.ToUpperInvariant();
        if (method == "OPTIONS")
        {
            response.StatusCode = (int)HttpStatusCode.NoContent;
            response.Headers["Allow"] = "POST, GET, DELETE";
            return;
        }

        if (method == "DELETE")
        {
            var sessionId = request.Headers["MCP-Session-Id"];
            if (!string.IsNullOrEmpty(sessionId))
            {
                _sessions.TryRemove(sessionId, out _);
            }
            response.StatusCode = (int)HttpStatusCode.NoContent;
            return;
        }

        if (method == "GET")
        {
            var accept = request.Headers["Accept"] ?? string.Empty;
            if (accept.Contains("text/event-stream", StringComparison.OrdinalIgnoreCase))
            {
                await HandleNotificationStreamAsync(response, ct);
                return;
            }

            response.StatusCode = (int)HttpStatusCode.MethodNotAllowed;
            response.Headers["Allow"] = "POST, GET, DELETE";
            await WriteJsonAsync(response, HttpStatusCode.MethodNotAllowed, new
            {
                error = "Send JSON-RPC 2.0 requests via POST /mcp, or open an SSE notification stream with Accept: text/event-stream."
            }, ct);
            return;
        }

        if (method != "POST")
        {
            response.Headers["Allow"] = "POST, GET, DELETE";
            await WriteJsonAsync(response, HttpStatusCode.MethodNotAllowed, new { error = "Method not allowed." }, ct);
            return;
        }

        var bodyBytes = await ReadBodyBytesAsync(request, ct);
        if (bodyBytes is null)
        {
            await WriteJsonAsync(response, HttpStatusCode.BadRequest,
                CreateJsonRpcError(null, -32700, "Request body is empty or exceeds size limit."), ct);
            return;
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(bodyBytes);
        }
        catch (JsonException ex)
        {
            await WriteJsonAsync(response, HttpStatusCode.BadRequest,
                CreateJsonRpcError(null, -32700, $"Parse error: {ex.Message}"), ct);
            return;
        }

        using (doc)
        {
            var incomingSessionId = request.Headers["MCP-Session-Id"];
            string? outgoingSessionId = incomingSessionId;
            string? negotiatedVersion = request.Headers["MCP-Protocol-Version"];

            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                var responses = new List<object>();
                foreach (var item in doc.RootElement.EnumerateArray())
                {
                    var (rpcResponse, newSession, newVersion) = await DispatchSingleAsync(item, ct);
                    if (newSession is not null) outgoingSessionId = newSession;
                    if (newVersion is not null) negotiatedVersion = newVersion;
                    if (rpcResponse is not null) responses.Add(rpcResponse);
                }

                ApplyMcpHeaders(response, outgoingSessionId, negotiatedVersion);
                if (responses.Count == 0)
                {
                    response.StatusCode = (int)HttpStatusCode.Accepted;
                    return;
                }

                await WriteJsonAsync(response, HttpStatusCode.OK, responses, ct);
                return;
            }

            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                await WriteJsonAsync(response, HttpStatusCode.BadRequest,
                    CreateJsonRpcError(null, -32600, "Invalid Request: expected a JSON-RPC object or array."), ct);
                return;
            }

            var (singleResponse, createdSession, protocolVersion) = await DispatchSingleAsync(doc.RootElement, ct);
            if (createdSession is not null) outgoingSessionId = createdSession;
            if (protocolVersion is not null) negotiatedVersion = protocolVersion;

            ApplyMcpHeaders(response, outgoingSessionId, negotiatedVersion);
            if (singleResponse is null)
            {
                response.StatusCode = (int)HttpStatusCode.Accepted;
                return;
            }

            await WriteJsonAsync(response, HttpStatusCode.OK, singleResponse, ct);
        }
    }

    public void DisconnectAllClients()
    {
        foreach (var (_, channel) in _sseClients)
        {
            channel.Writer.TryComplete();
        }
        _sseClients.Clear();
        _sessions.Clear();
    }

    private async Task<(object? Response, string? SessionId, string? ProtocolVersion)> DispatchSingleAsync(
        JsonElement message,
        CancellationToken ct)
    {
        if (message.ValueKind != JsonValueKind.Object)
        {
            return (CreateJsonRpcError(null, -32600, "Invalid Request."), null, null);
        }

        var hasId = message.TryGetProperty("id", out var idElement) &&
                    idElement.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null);
        object? id = hasId ? CloneId(idElement) : null;

        if (!message.TryGetProperty("method", out var methodProp) || methodProp.ValueKind != JsonValueKind.String)
        {
            // JSON-RPC client response (e.g. to a server ping) or malformed frame
            if (!hasId)
            {
                return (null, null, null);
            }
            return (CreateJsonRpcError(id, -32600, "Invalid Request: missing method."), null, null);
        }

        var rpcMethod = methodProp.GetString()!;
        JsonElement? parameters = message.TryGetProperty("params", out var p) && p.ValueKind == JsonValueKind.Object
            ? p
            : null;

        // Notifications have no id and expect no JSON-RPC response body.
        if (!hasId)
        {
            _logger.LogDebug("Received MCP notification {Method}", rpcMethod);
            return (null, null, null);
        }

        try
        {
            switch (rpcMethod)
            {
                case "initialize":
                {
                    var requestedVersion = GetOptionalString(parameters, "protocolVersion");
                    var negotiated = requestedVersion is not null &&
                                     SupportedProtocolVersions.Contains(requestedVersion, StringComparer.Ordinal)
                        ? requestedVersion
                        : LatestProtocolVersion;

                    var sessionId = Guid.NewGuid().ToString("N");
                    _sessions[sessionId] = 0;

                    var initResult = new
                    {
                        protocolVersion = negotiated,
                        capabilities = new
                        {
                            tools = new { listChanged = false },
                            resources = new { subscribe = false, listChanged = false }
                        },
                        serverInfo = new
                        {
                            name = "AlwaysRun",
                            version = "1.0.0"
                        },
                        instructions =
                            "AlwaysRun is a Windows process supervisor running on the host machine. " +
                            "Use the alwaysrun_* tools to inspect status, start/stop/restart/pause/resume applications, " +
                            "toggle global automatic restart pause, add/update/remove managed applications, view or clear " +
                            "recovery history, and browse host files. Most per-app tools accept either appId (GUID) or displayName."
                    };

                    return (CreateJsonRpcResult(id, initResult), sessionId, negotiated);
                }

                case "ping":
                    return (CreateJsonRpcResult(id, new { }), null, null);

                case "tools/list":
                    return (CreateJsonRpcResult(id, new { tools = ToolDefinitions }), null, null);

                case "tools/call":
                {
                    var toolName = GetOptionalString(parameters, "name");
                    if (string.IsNullOrWhiteSpace(toolName))
                    {
                        return (CreateJsonRpcError(id, -32602, "Missing required parameter 'name'."), null, null);
                    }

                    JsonElement? arguments = parameters.HasValue &&
                                             parameters.Value.TryGetProperty("arguments", out var argsEl) &&
                                             argsEl.ValueKind == JsonValueKind.Object
                        ? argsEl
                        : null;

                    var callResult = await ExecuteToolAsync(toolName, arguments, ct);
                    return (callResult.JsonRpcError is not null
                        ? CreateJsonRpcError(id, callResult.JsonRpcError.Value.Code, callResult.JsonRpcError.Value.Message)
                        : CreateJsonRpcResult(id, callResult.ToolPayload!), null, null);
                }

                case "resources/list":
                    return (CreateJsonRpcResult(id, new { resources = StaticResources }), null, null);

                case "resources/templates/list":
                    return (CreateJsonRpcResult(id, new { resourceTemplates = ResourceTemplates }), null, null);

                case "resources/read":
                {
                    var uri = GetOptionalString(parameters, "uri");
                    if (string.IsNullOrWhiteSpace(uri))
                    {
                        return (CreateJsonRpcError(id, -32602, "Missing required parameter 'uri'."), null, null);
                    }

                    var resourceResult = await ReadResourceAsync(uri, ct);
                    return (resourceResult.Error is not null
                        ? CreateJsonRpcError(id, -32002, resourceResult.Error)
                        : CreateJsonRpcResult(id, resourceResult.Payload!), null, null);
                }

                default:
                    return (CreateJsonRpcError(id, -32601, $"Method not found: {rpcMethod}"), null, null);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Error executing MCP method {Method}", rpcMethod);
            return (CreateJsonRpcError(id, -32603, $"Internal error: {ex.Message}"), null, null);
        }
    }

    private async Task<(object? ToolPayload, (int Code, string Message)? JsonRpcError)> ExecuteToolAsync(
        string toolName,
        JsonElement? args,
        CancellationToken ct)
    {
        switch (toolName)
        {
            case "alwaysrun_get_status":
                return (ToolOk(BuildStatusPayload()), null);

            case "alwaysrun_get_app":
            {
                var resolved = ResolveApp(args);
                if (!resolved.IsSuccess || resolved.Value is null)
                {
                    return (ToolError(resolved.Error!), null);
                }
                return (ToolOk(new { app = resolved.Value }), null);
            }

            case "alwaysrun_start_app":
            {
                var resolved = ResolveApp(args);
                if (!resolved.IsSuccess || resolved.Value is null)
                {
                    return (ToolError(resolved.Error!), null);
                }

                var result = await _coordinator.StartAppAsync(resolved.Value.Id, ct);
                if (!result.IsSuccess) return (ToolError(result.Error!), null);
                return (ToolOk(new { action = "started", app = FindApp(resolved.Value.Id) }), null);
            }

            case "alwaysrun_stop_app":
            {
                var resolved = ResolveApp(args);
                if (!resolved.IsSuccess || resolved.Value is null)
                {
                    return (ToolError(resolved.Error!), null);
                }

                var result = await _coordinator.StopAppAsync(resolved.Value.Id, ct);
                if (!result.IsSuccess) return (ToolError(result.Error!), null);
                return (ToolOk(new { action = "stopped", app = FindApp(resolved.Value.Id) }), null);
            }

            case "alwaysrun_restart_app":
            {
                var resolved = ResolveApp(args);
                if (!resolved.IsSuccess || resolved.Value is null)
                {
                    return (ToolError(resolved.Error!), null);
                }

                var app = resolved.Value;
                var stopResult = await _coordinator.StopAppAsync(app.Id, ct);
                if (!stopResult.IsSuccess) return (ToolError(stopResult.Error!), null);

                var startResult = app.IsPaused
                    ? await _coordinator.ResumeAppAsync(app.Id, ct)
                    : await _coordinator.StartAppAsync(app.Id, ct);
                if (!startResult.IsSuccess) return (ToolError(startResult.Error!), null);

                return (ToolOk(new { action = "restarted", app = FindApp(app.Id) }), null);
            }

            case "alwaysrun_pause_app":
            {
                var resolved = ResolveApp(args);
                if (!resolved.IsSuccess || resolved.Value is null)
                {
                    return (ToolError(resolved.Error!), null);
                }

                var result = await _coordinator.PauseAppAsync(resolved.Value.Id, ct);
                if (!result.IsSuccess) return (ToolError(result.Error!), null);
                return (ToolOk(new { action = "paused", app = FindApp(resolved.Value.Id) }), null);
            }

            case "alwaysrun_resume_app":
            {
                var resolved = ResolveApp(args);
                if (!resolved.IsSuccess || resolved.Value is null)
                {
                    return (ToolError(resolved.Error!), null);
                }

                var result = await _coordinator.ResumeAppAsync(resolved.Value.Id, ct);
                if (!result.IsSuccess) return (ToolError(result.Error!), null);
                return (ToolOk(new { action = "resumed", app = FindApp(resolved.Value.Id) }), null);
            }

            case "alwaysrun_start_all":
                await _coordinator.StartAllAsync(ct);
                return (ToolOk(BuildStatusPayload()), null);

            case "alwaysrun_stop_all":
                await _coordinator.StopAllAsync(ct);
                return (ToolOk(BuildStatusPayload()), null);

            case "alwaysrun_pause_all":
                await _coordinator.PauseAllAsync(ct);
                return (ToolOk(BuildStatusPayload()), null);

            case "alwaysrun_resume_all":
                await _coordinator.ResumeAllAsync(ct);
                return (ToolOk(BuildStatusPayload()), null);

            case "alwaysrun_set_global_pause":
            {
                var paused = GetOptionalBool(args, "paused");
                if (!paused.HasValue)
                {
                    return (ToolError("Required boolean argument 'paused' was not provided."), null);
                }

                await _coordinator.SetAutoRestartPausedAsync(paused.Value, ct);
                return (ToolOk(BuildStatusPayload()), null);
            }

            case "alwaysrun_add_app":
            {
                var displayName = GetOptionalString(args, "displayName");
                var filePath = GetOptionalString(args, "filePath");
                if (string.IsNullOrWhiteSpace(displayName) || string.IsNullOrWhiteSpace(filePath))
                {
                    return (ToolError("Required arguments 'displayName' and 'filePath' must be provided."), null);
                }

                if (!TryParseRestartMethod(GetOptionalString(args, "scheduledRestartMethod"), out var method, out var methodError))
                {
                    return (ToolError(methodError!), null);
                }

                var config = new ManagedAppConfig
                {
                    Id = Guid.NewGuid(),
                    DisplayName = displayName,
                    FilePath = filePath,
                    AppType = AppType.Exe,
                    Arguments = GetOptionalString(args, "arguments"),
                    WorkingDirectory = GetOptionalString(args, "workingDirectory") ?? string.Empty,
                    IsPaused = GetOptionalBool(args, "isPaused") ?? false,
                    UsePowerShellBypass = GetOptionalBool(args, "usePowerShellBypass") ?? false,
                    RestartDelaySeconds = GetOptionalInt(args, "restartDelaySeconds") ?? 2,
                    ScheduledRestartEnabled = GetOptionalBool(args, "scheduledRestartEnabled") ?? false,
                    ScheduledRestartIntervalHours = GetOptionalInt(args, "scheduledRestartIntervalHours") ?? 24,
                    ScheduledRestartMethod = method ?? ScheduledRestartMethod.ForceKill,
                    GracefulShutdownCommand = GetOptionalString(args, "gracefulShutdownCommand")
                };

                var addResult = await _coordinator.AddAppAsync(config, ct);
                if (!addResult.IsSuccess || addResult.Value is null)
                {
                    return (ToolError(addResult.Error ?? "Failed to add application."), null);
                }

                return (ToolOk(new { action = "added", app = addResult.Value }), null);
            }

            case "alwaysrun_update_app":
            {
                var resolved = ResolveApp(args);
                if (!resolved.IsSuccess || resolved.Value is null)
                {
                    return (ToolError(resolved.Error!), null);
                }

                var existing = resolved.Value;
                if (!TryParseRestartMethod(GetOptionalString(args, "scheduledRestartMethod"), out var method, out var methodError))
                {
                    return (ToolError(methodError!), null);
                }

                // Partial update: merge only supplied properties onto the existing config.
                var newDisplayName = GetOptionalString(args, "newDisplayName")
                    ?? (HasProperty(args, "appId") ? GetOptionalString(args, "displayName") : null)
                    ?? existing.DisplayName;

                var updatedConfig = new ManagedAppConfig
                {
                    Id = existing.Id,
                    DisplayName = newDisplayName,
                    FilePath = GetOptionalString(args, "filePath") ?? existing.FilePath,
                    AppType = existing.AppType,
                    Arguments = HasProperty(args, "arguments") ? GetOptionalString(args, "arguments") : existing.Arguments,
                    WorkingDirectory = HasProperty(args, "workingDirectory")
                        ? (GetOptionalString(args, "workingDirectory") ?? string.Empty)
                        : existing.WorkingDirectory,
                    IsPaused = existing.IsPaused,
                    UsePowerShellBypass = GetOptionalBool(args, "usePowerShellBypass") ?? existing.UsePowerShellBypass,
                    RestartDelaySeconds = GetOptionalInt(args, "restartDelaySeconds") ?? existing.RestartDelaySeconds,
                    ScheduledRestartEnabled = GetOptionalBool(args, "scheduledRestartEnabled") ?? existing.ScheduledRestartEnabled,
                    ScheduledRestartIntervalHours = GetOptionalInt(args, "scheduledRestartIntervalHours") ?? existing.ScheduledRestartIntervalHours,
                    ScheduledRestartMethod = method ?? existing.ScheduledRestartMethod,
                    GracefulShutdownCommand = HasProperty(args, "gracefulShutdownCommand")
                        ? GetOptionalString(args, "gracefulShutdownCommand")
                        : existing.GracefulShutdownCommand
                };

                var updateResult = await _coordinator.UpdateAppAsync(updatedConfig, ct);
                if (!updateResult.IsSuccess || updateResult.Value is null)
                {
                    return (ToolError(updateResult.Error ?? "Failed to update application."), null);
                }

                return (ToolOk(new { action = "updated", app = updateResult.Value }), null);
            }

            case "alwaysrun_remove_app":
            {
                var resolved = ResolveApp(args);
                if (!resolved.IsSuccess || resolved.Value is null)
                {
                    return (ToolError(resolved.Error!), null);
                }

                var result = await _coordinator.RemoveAppAsync(resolved.Value.Id, ct);
                if (!result.IsSuccess) return (ToolError(result.Error!), null);
                return (ToolOk(new { action = "removed", appId = resolved.Value.Id, displayName = resolved.Value.DisplayName }), null);
            }

            case "alwaysrun_get_history":
            {
                var resolved = ResolveApp(args);
                if (!resolved.IsSuccess || resolved.Value is null)
                {
                    return (ToolError(resolved.Error!), null);
                }

                var maxEntries = Math.Clamp(GetOptionalInt(args, "maxEntries") ?? 100, 1, 2000);
                var events = await _coordinator.GetHistoryAsync(resolved.Value.Id, maxEntries, ct);
                return (ToolOk(new
                {
                    appId = resolved.Value.Id,
                    displayName = resolved.Value.DisplayName,
                    count = events.Count,
                    events
                }), null);
            }

            case "alwaysrun_clear_history":
            {
                var resolved = ResolveApp(args);
                if (!resolved.IsSuccess || resolved.Value is null)
                {
                    return (ToolError(resolved.Error!), null);
                }

                await _coordinator.ClearHistoryAsync(resolved.Value.Id, ct);
                return (ToolOk(new { action = "history_cleared", appId = resolved.Value.Id, displayName = resolved.Value.DisplayName }), null);
            }

            case "alwaysrun_browse_files":
            {
                var path = GetOptionalString(args, "path");
                var directoriesOnly = GetOptionalBool(args, "directoriesOnly") ?? false;
                var browse = _browseFiles(path, directoriesOnly);
                if (!browse.IsSuccess)
                {
                    return (ToolError(browse.Error ?? "Could not browse path."), null);
                }

                return (ToolOk(new
                {
                    currentPath = browse.CurrentPath,
                    parentPath = browse.ParentPath,
                    entries = browse.Entries
                }), null);
            }

            default:
                return (null, (-32602, $"Unknown tool: {toolName}"));
        }
    }

    private async Task<(object? Payload, string? Error)> ReadResourceAsync(string uri, CancellationToken ct)
    {
        if (string.Equals(uri, "alwaysrun://state", StringComparison.OrdinalIgnoreCase))
        {
            return (WrapResource(uri, BuildStatusPayload()), null);
        }

        if (string.Equals(uri, "alwaysrun://apps", StringComparison.OrdinalIgnoreCase))
        {
            return (WrapResource(uri, new { apps = _coordinator.GetSnapshot().Apps }), null);
        }

        const string appPrefix = "alwaysrun://apps/";
        if (uri.StartsWith(appPrefix, StringComparison.OrdinalIgnoreCase))
        {
            var remainder = uri[appPrefix.Length..].TrimEnd('/');
            var segments = remainder.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length >= 1 && Guid.TryParse(segments[0], out var appId))
            {
                var app = FindApp(appId);
                if (app is null)
                {
                    return (null, $"Application not found: {appId}");
                }

                if (segments.Length == 1)
                {
                    return (WrapResource(uri, app), null);
                }

                if (segments.Length == 2 && string.Equals(segments[1], "history", StringComparison.OrdinalIgnoreCase))
                {
                    var events = await _coordinator.GetHistoryAsync(appId, 500, ct);
                    return (WrapResource(uri, new { appId, displayName = app.DisplayName, events }), null);
                }
            }
        }

        return (null, $"Resource not found: {uri}");
    }

    private async Task HandleNotificationStreamAsync(HttpListenerResponse response, CancellationToken ct)
    {
        response.StatusCode = (int)HttpStatusCode.OK;
        response.ContentType = "text/event-stream; charset=utf-8";
        response.Headers["Cache-Control"] = "no-cache";
        response.Headers["Connection"] = "keep-alive";
        response.SendChunked = true;

        var clientId = Guid.NewGuid();
        var channel = Channel.CreateBounded<string>(new BoundedChannelOptions(4)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });

        _sseClients[clientId] = channel;
        try
        {
            await WriteSseFrameAsync(response.OutputStream, ": connected\n\n", ct);

            while (!ct.IsCancellationRequested)
            {
                using var keepAliveCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                keepAliveCts.CancelAfter(SseKeepAliveInterval);

                try
                {
                    if (await channel.Reader.WaitToReadAsync(keepAliveCts.Token))
                    {
                        while (channel.Reader.TryRead(out var jsonRpcNotification))
                        {
                            await WriteSseFrameAsync(response.OutputStream, $"event: message\ndata: {jsonRpcNotification}\n\n", ct);
                        }
                    }
                    else
                    {
                        break;
                    }
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    await WriteSseFrameAsync(response.OutputStream, ": keepalive\n\n", ct);
                }
            }
        }
        finally
        {
            _sseClients.TryRemove(clientId, out _);
            channel.Writer.TryComplete();
        }
    }

    private void OnCoordinatorStateChanged(object? sender, AppStateSnapshot snapshot)
    {
        if (_sseClients.IsEmpty)
        {
            return;
        }

        var notification = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            method = "notifications/resources/updated",
            @params = new { uri = "alwaysrun://state" }
        }, JsonOptions);

        foreach (var (_, channel) in _sseClients)
        {
            channel.Writer.TryWrite(notification);
        }
    }

    private Result<ManagedAppSnapshot> ResolveApp(JsonElement? args)
    {
        var apps = _coordinator.GetSnapshot().Apps;
        var appIdRaw = GetOptionalString(args, "appId");

        if (!string.IsNullOrWhiteSpace(appIdRaw))
        {
            if (!Guid.TryParse(appIdRaw.Trim(), out var id))
            {
                return Result<ManagedAppSnapshot>.Failure($"Invalid appId GUID: '{appIdRaw}'.");
            }

            var byId = apps.FirstOrDefault(a => a.Id == id);
            return byId is not null
                ? Result<ManagedAppSnapshot>.Success(byId)
                : Result<ManagedAppSnapshot>.Failure($"Application not found for appId '{id}'.");
        }

        var name = GetOptionalString(args, "displayName");
        if (!string.IsNullOrWhiteSpace(name))
        {
            var matches = apps
                .Where(a => string.Equals(a.DisplayName, name.Trim(), StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (matches.Count == 1)
            {
                return Result<ManagedAppSnapshot>.Success(matches[0]);
            }

            if (matches.Count > 1)
            {
                var ids = string.Join(", ", matches.Select(m => m.Id));
                return Result<ManagedAppSnapshot>.Failure(
                    $"Multiple applications match displayName '{name}'. Specify appId instead: {ids}");
            }

            return Result<ManagedAppSnapshot>.Failure($"Application not found for displayName '{name}'.");
        }

        return Result<ManagedAppSnapshot>.Failure("Provide either 'appId' (GUID) or 'displayName'.");
    }

    private ManagedAppSnapshot? FindApp(Guid appId) =>
        _coordinator.GetSnapshot().Apps.FirstOrDefault(a => a.Id == appId);

    private object BuildStatusPayload()
    {
        var snapshot = _coordinator.GetSnapshot();
        var urls = _getListeningUrls();
        return new
        {
            machineName = snapshot.MachineName,
            autoRestartPaused = snapshot.AutoRestartPaused,
            webUiEnabled = snapshot.WebUiEnabled,
            mcpEnabled = snapshot.McpEnabled,
            webUiPort = snapshot.WebUiPort,
            listeningUrls = urls,
            mcpEndpoints = snapshot.McpEnabled ? urls.Select(u => $"{u}/mcp").ToList() : [],
            apps = snapshot.Apps
        };
    }

    private static object WrapResource(string uri, object payload) => new
    {
        contents = new[]
        {
            new
            {
                uri,
                mimeType = "application/json",
                text = JsonSerializer.Serialize(payload, PrettyJsonOptions)
            }
        }
    };

    private static object ToolOk(object structuredPayload) => new
    {
        content = new[]
        {
            new
            {
                type = "text",
                text = JsonSerializer.Serialize(structuredPayload, PrettyJsonOptions)
            }
        },
        structuredContent = structuredPayload,
        isError = false
    };

    private static object ToolError(string message) => new
    {
        content = new[]
        {
            new
            {
                type = "text",
                text = message
            }
        },
        isError = true
    };

    private static object CreateJsonRpcResult(object? id, object result) => new
    {
        jsonrpc = "2.0",
        id,
        result
    };

    private static object CreateJsonRpcError(object? id, int code, string message) => new
    {
        jsonrpc = "2.0",
        id,
        error = new { code, message }
    };

    private static object? CloneId(JsonElement id) => id.ValueKind switch
    {
        JsonValueKind.String => id.GetString(),
        JsonValueKind.Number => id.TryGetInt64(out var l) ? l : id.GetDouble(),
        _ => null
    };

    private static bool HasProperty(JsonElement? obj, string name) =>
        obj.HasValue && obj.Value.TryGetProperty(name, out _);

    private static string? GetOptionalString(JsonElement? obj, string name)
    {
        if (!obj.HasValue || !obj.Value.TryGetProperty(name, out var prop))
        {
            return null;
        }
        return prop.ValueKind == JsonValueKind.String ? prop.GetString() : null;
    }

    private static bool? GetOptionalBool(JsonElement? obj, string name)
    {
        if (!obj.HasValue || !obj.Value.TryGetProperty(name, out var prop))
        {
            return null;
        }
        return prop.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => null
        };
    }

    private static int? GetOptionalInt(JsonElement? obj, string name)
    {
        if (!obj.HasValue || !obj.Value.TryGetProperty(name, out var prop))
        {
            return null;
        }
        return prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out var value) ? value : null;
    }

    private static bool TryParseRestartMethod(
        string? raw,
        out ScheduledRestartMethod? method,
        out string? error)
    {
        method = null;
        error = null;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return true;
        }

        if (Enum.TryParse<ScheduledRestartMethod>(raw.Trim(), ignoreCase: true, out var parsed))
        {
            method = parsed;
            return true;
        }

        error = $"Invalid scheduledRestartMethod '{raw}'. Allowed values: forceKill, gracefulCommand, ctrlCThenY.";
        return false;
    }

    private static void ApplyMcpHeaders(HttpListenerResponse response, string? sessionId, string? protocolVersion)
    {
        if (!string.IsNullOrEmpty(sessionId))
        {
            response.Headers["MCP-Session-Id"] = sessionId;
        }

        response.Headers["MCP-Protocol-Version"] = !string.IsNullOrEmpty(protocolVersion)
            ? protocolVersion
            : LatestProtocolVersion;
    }

    private static async Task<byte[]?> ReadBodyBytesAsync(HttpListenerRequest request, CancellationToken ct)
    {
        if (!request.HasEntityBody || request.ContentLength64 > MaxRequestBodyBytes)
        {
            return null;
        }

        using var buffer = new MemoryStream();
        var chunk = new byte[4096];
        var total = 0;
        while (true)
        {
            var read = await request.InputStream.ReadAsync(chunk, ct);
            if (read == 0)
            {
                break;
            }

            total += read;
            if (total > MaxRequestBodyBytes)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        return total == 0 ? null : buffer.ToArray();
    }

    private static async Task WriteSseFrameAsync(Stream output, string frame, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(frame);
        await output.WriteAsync(bytes, ct);
        await output.FlushAsync(ct);
    }

    private static async Task WriteJsonAsync(
        HttpListenerResponse response,
        HttpStatusCode statusCode,
        object payload,
        CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(payload, JsonOptions);
        var bytes = Encoding.UTF8.GetBytes(json);
        response.StatusCode = (int)statusCode;
        response.ContentType = "application/json; charset=utf-8";
        response.Headers["Cache-Control"] = "no-store";
        response.ContentLength64 = bytes.Length;
        await response.OutputStream.WriteAsync(bytes, ct);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _coordinator.StateChanged -= OnCoordinatorStateChanged;
        DisconnectAllClients();
    }

    private static readonly object[] StaticResources =
    [
        new
        {
            uri = "alwaysrun://state",
            name = "AlwaysRun State",
            description = "Current host information, settings, listening endpoints, and all managed applications.",
            mimeType = "application/json"
        },
        new
        {
            uri = "alwaysrun://apps",
            name = "Managed Applications",
            description = "List of all managed applications and their current process status.",
            mimeType = "application/json"
        }
    ];

    private static readonly object[] ResourceTemplates =
    [
        new
        {
            uriTemplate = "alwaysrun://apps/{appId}",
            name = "Managed Application",
            description = "Configuration and runtime status of a single managed application by GUID.",
            mimeType = "application/json"
        },
        new
        {
            uriTemplate = "alwaysrun://apps/{appId}/history",
            name = "Application Recovery History",
            description = "Recent crash, start, stop, pause, resume, and scheduled restart events for an application.",
            mimeType = "application/json"
        }
    ];

    private static JsonNode Schema(string json) => JsonNode.Parse(json)!;

    private static readonly object[] ToolDefinitions =
    [
        new
        {
            name = "alwaysrun_get_status",
            description = "Get AlwaysRun host status, global auto-restart pause state, active URLs, and all managed applications with their live status, timestamps, exit codes, and errors.",
            inputSchema = Schema("""{ "type": "object", "properties": {}, "additionalProperties": false }"""),
            annotations = new { readOnlyHint = true, destructiveHint = false, idempotentHint = true, openWorldHint = false }
        },
        new
        {
            name = "alwaysrun_get_app",
            description = "Get full configuration and live status for a single managed application by appId (GUID) or displayName.",
            inputSchema = Schema("""
            {
              "type": "object",
              "properties": {
                "appId": { "type": "string", "description": "Application GUID." },
                "displayName": { "type": "string", "description": "Case-insensitive display name of the application." }
              },
              "additionalProperties": false
            }
            """),
            annotations = new { readOnlyHint = true, destructiveHint = false, idempotentHint = true, openWorldHint = false }
        },
        new
        {
            name = "alwaysrun_start_app",
            description = "Start a stopped or errored managed application (resets backoff).",
            inputSchema = Schema("""
            {
              "type": "object",
              "properties": {
                "appId": { "type": "string", "description": "Application GUID." },
                "displayName": { "type": "string", "description": "Case-insensitive display name." }
              },
              "additionalProperties": false
            }
            """),
            annotations = new { readOnlyHint = false, destructiveHint = false, idempotentHint = true, openWorldHint = false }
        },
        new
        {
            name = "alwaysrun_stop_app",
            description = "Stop a running managed application and cancel any pending automatic restarts.",
            inputSchema = Schema("""
            {
              "type": "object",
              "properties": {
                "appId": { "type": "string", "description": "Application GUID." },
                "displayName": { "type": "string", "description": "Case-insensitive display name." }
              },
              "additionalProperties": false
            }
            """),
            annotations = new { readOnlyHint = false, destructiveHint = true, idempotentHint = true, openWorldHint = false }
        },
        new
        {
            name = "alwaysrun_restart_app",
            description = "Stop (if running) and immediately start a managed application (resumes it if paused).",
            inputSchema = Schema("""
            {
              "type": "object",
              "properties": {
                "appId": { "type": "string", "description": "Application GUID." },
                "displayName": { "type": "string", "description": "Case-insensitive display name." }
              },
              "additionalProperties": false
            }
            """),
            annotations = new { readOnlyHint = false, destructiveHint = true, idempotentHint = false, openWorldHint = false }
        },
        new
        {
            name = "alwaysrun_pause_app",
            description = "Pause monitoring for an application and stop it so it will not auto-restart until resumed.",
            inputSchema = Schema("""
            {
              "type": "object",
              "properties": {
                "appId": { "type": "string", "description": "Application GUID." },
                "displayName": { "type": "string", "description": "Case-insensitive display name." }
              },
              "additionalProperties": false
            }
            """),
            annotations = new { readOnlyHint = false, destructiveHint = true, idempotentHint = true, openWorldHint = false }
        },
        new
        {
            name = "alwaysrun_resume_app",
            description = "Resume monitoring for a paused application and start it immediately.",
            inputSchema = Schema("""
            {
              "type": "object",
              "properties": {
                "appId": { "type": "string", "description": "Application GUID." },
                "displayName": { "type": "string", "description": "Case-insensitive display name." }
              },
              "additionalProperties": false
            }
            """),
            annotations = new { readOnlyHint = false, destructiveHint = false, idempotentHint = true, openWorldHint = false }
        },
        new
        {
            name = "alwaysrun_start_all",
            description = "Start all non-paused applications that are not already running.",
            inputSchema = Schema("""{ "type": "object", "properties": {}, "additionalProperties": false }"""),
            annotations = new { readOnlyHint = false, destructiveHint = false, idempotentHint = true, openWorldHint = false }
        },
        new
        {
            name = "alwaysrun_stop_all",
            description = "Stop all running applications and cancel all pending restarts.",
            inputSchema = Schema("""{ "type": "object", "properties": {}, "additionalProperties": false }"""),
            annotations = new { readOnlyHint = false, destructiveHint = true, idempotentHint = true, openWorldHint = false }
        },
        new
        {
            name = "alwaysrun_pause_all",
            description = "Pause monitoring and stop all applications.",
            inputSchema = Schema("""{ "type": "object", "properties": {}, "additionalProperties": false }"""),
            annotations = new { readOnlyHint = false, destructiveHint = true, idempotentHint = true, openWorldHint = false }
        },
        new
        {
            name = "alwaysrun_resume_all",
            description = "Resume monitoring and start all paused applications.",
            inputSchema = Schema("""{ "type": "object", "properties": {}, "additionalProperties": false }"""),
            annotations = new { readOnlyHint = false, destructiveHint = false, idempotentHint = true, openWorldHint = false }
        },
        new
        {
            name = "alwaysrun_set_global_pause",
            description = "Globally pause or resume automatic crash and scheduled restarts without stopping currently running processes.",
            inputSchema = Schema("""
            {
              "type": "object",
              "properties": {
                "paused": { "type": "boolean", "description": "True to pause automatic restarts globally; false to resume and start missing non-paused apps." }
              },
              "required": ["paused"],
              "additionalProperties": false
            }
            """),
            annotations = new { readOnlyHint = false, destructiveHint = false, idempotentHint = true, openWorldHint = false }
        },
        new
        {
            name = "alwaysrun_add_app",
            description = "Add a new executable (.exe), PowerShell script (.ps1), or batch file (.bat/.cmd) to AlwaysRun and start it unless isPaused is true.",
            inputSchema = Schema("""
            {
              "type": "object",
              "properties": {
                "displayName": { "type": "string", "description": "Display name (1-100 chars)." },
                "filePath": { "type": "string", "description": "Full path on the host to an existing .exe, .ps1, .bat, or .cmd file." },
                "arguments": { "type": "string", "description": "Optional command-line arguments." },
                "workingDirectory": { "type": "string", "description": "Optional working directory (defaults to the file's directory)." },
                "restartDelaySeconds": { "type": "integer", "minimum": 1, "maximum": 86400, "description": "Initial delay in seconds before restart (default: 2)." },
                "usePowerShellBypass": { "type": "boolean", "description": "Pass -ExecutionPolicy Bypass for .ps1 scripts." },
                "scheduledRestartEnabled": { "type": "boolean", "description": "Enable periodic scheduled restarts." },
                "scheduledRestartIntervalHours": { "type": "integer", "minimum": 1, "maximum": 720, "description": "Hours between scheduled restarts (default: 24)." },
                "scheduledRestartMethod": { "type": "string", "enum": ["forceKill", "gracefulCommand", "ctrlCThenY"], "description": "How scheduled restart stops the process." },
                "gracefulShutdownCommand": { "type": "string", "description": "Command executed via cmd.exe when scheduledRestartMethod is gracefulCommand." },
                "isPaused": { "type": "boolean", "description": "If true, add in Paused state without starting immediately." }
              },
              "required": ["displayName", "filePath"],
              "additionalProperties": false
            }
            """),
            annotations = new { readOnlyHint = false, destructiveHint = false, idempotentHint = false, openWorldHint = false }
        },
        new
        {
            name = "alwaysrun_update_app",
            description = "Update configuration fields of an existing managed application (supports partial updates; unspecified fields are preserved).",
            inputSchema = Schema("""
            {
              "type": "object",
              "properties": {
                "appId": { "type": "string", "description": "Application GUID to update." },
                "displayName": { "type": "string", "description": "Existing display name (when appId is omitted) or new display name (when appId is provided)." },
                "newDisplayName": { "type": "string", "description": "Optional new display name when looking up by displayName." },
                "filePath": { "type": "string", "description": "New full path to an existing .exe, .ps1, .bat, or .cmd file." },
                "arguments": { "type": "string", "description": "Updated command-line arguments (empty string clears)." },
                "workingDirectory": { "type": "string", "description": "Updated working directory." },
                "restartDelaySeconds": { "type": "integer", "minimum": 1, "maximum": 86400 },
                "usePowerShellBypass": { "type": "boolean" },
                "scheduledRestartEnabled": { "type": "boolean" },
                "scheduledRestartIntervalHours": { "type": "integer", "minimum": 1, "maximum": 720 },
                "scheduledRestartMethod": { "type": "string", "enum": ["forceKill", "gracefulCommand", "ctrlCThenY"] },
                "gracefulShutdownCommand": { "type": "string" }
              },
              "additionalProperties": false
            }
            """),
            annotations = new { readOnlyHint = false, destructiveHint = false, idempotentHint = true, openWorldHint = false }
        },
        new
        {
            name = "alwaysrun_remove_app",
            description = "Stop, remove a managed application from AlwaysRun, and delete its recovery history.",
            inputSchema = Schema("""
            {
              "type": "object",
              "properties": {
                "appId": { "type": "string", "description": "Application GUID." },
                "displayName": { "type": "string", "description": "Case-insensitive display name." }
              },
              "additionalProperties": false
            }
            """),
            annotations = new { readOnlyHint = false, destructiveHint = true, idempotentHint = false, openWorldHint = false }
        },
        new
        {
            name = "alwaysrun_get_history",
            description = "Read recent crash, start, stop, pause, resume, and scheduled restart recovery events for an application (newest first).",
            inputSchema = Schema("""
            {
              "type": "object",
              "properties": {
                "appId": { "type": "string", "description": "Application GUID." },
                "displayName": { "type": "string", "description": "Case-insensitive display name." },
                "maxEntries": { "type": "integer", "minimum": 1, "maximum": 2000, "description": "Maximum events to return (default: 100)." }
              },
              "additionalProperties": false
            }
            """),
            annotations = new { readOnlyHint = true, destructiveHint = false, idempotentHint = true, openWorldHint = false }
        },
        new
        {
            name = "alwaysrun_clear_history",
            description = "Delete all recorded recovery history for an application.",
            inputSchema = Schema("""
            {
              "type": "object",
              "properties": {
                "appId": { "type": "string", "description": "Application GUID." },
                "displayName": { "type": "string", "description": "Case-insensitive display name." }
              },
              "additionalProperties": false
            }
            """),
            annotations = new { readOnlyHint = false, destructiveHint = true, idempotentHint = true, openWorldHint = false }
        },
        new
        {
            name = "alwaysrun_browse_files",
            description = "Browse drives, folders, and supported files (.exe, .ps1, .bat, .cmd) on the AlwaysRun host.",
            inputSchema = Schema("""
            {
              "type": "object",
              "properties": {
                "path": { "type": "string", "description": "Directory path on the host (omit or leave empty to list drives)." },
                "directoriesOnly": { "type": "boolean", "description": "If true, return only folders." }
              },
              "additionalProperties": false
            }
            """),
            annotations = new { readOnlyHint = true, destructiveHint = false, idempotentHint = true, openWorldHint = false }
        }
    ];
}

internal sealed record FileSystemEntry(string Name, string Path, bool IsDirectory);

internal sealed record BrowseResult(
    bool IsSuccess,
    HttpStatusCode StatusCode,
    string CurrentPath,
    string? ParentPath,
    IReadOnlyList<FileSystemEntry> Entries,
    string? Error = null);
