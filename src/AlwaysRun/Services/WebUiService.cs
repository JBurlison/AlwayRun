using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using AlwaysRun.Models;
using Microsoft.Extensions.Logging;

namespace AlwaysRun.Services;

/// <summary>
/// Embedded <see cref="HttpListener"/>-based Web UI and REST/SSE API bound exclusively
/// to loopback and private internal IP addresses.
/// </summary>
public sealed class WebUiService : IWebUiService
{
    private const int MaxRequestBodyBytes = 128 * 1024;
    private static readonly TimeSpan SseKeepAliveInterval = TimeSpan.FromSeconds(20);
    private static readonly HashSet<string> SupportedBrowseExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".ps1", ".bat", ".cmd"
    };

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    private readonly IAppCoordinator _coordinator;
    private readonly ILogger<WebUiService> _logger;
    private readonly Func<IReadOnlyList<IPAddress>> _localIpDiscovery;
    private readonly McpServerHandler _mcpHandler;
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private readonly ConcurrentDictionary<Guid, Channel<string>> _sseClients = new();

    private HttpListener? _listener;
    private CancellationTokenSource? _serverCts;
    private Task? _acceptLoopTask;
    private HashSet<string> _allowedHosts = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<string> _listeningUrls = [];
    private string? _lastError;
    private bool _disposed;

    public WebUiService(IAppCoordinator coordinator, ILogger<WebUiService> logger)
        : this(coordinator, logger, InternalNetworkGuard.DiscoverLocalInternalIpv4Addresses)
    {
    }

    internal WebUiService(
        IAppCoordinator coordinator,
        ILogger<WebUiService> logger,
        Func<IReadOnlyList<IPAddress>> localIpDiscovery)
    {
        _coordinator = coordinator;
        _logger = logger;
        _localIpDiscovery = localIpDiscovery;
        _mcpHandler = new McpServerHandler(
            coordinator,
            () => _listeningUrls,
            BrowseFileSystem,
            logger);

        _coordinator.StateChanged += OnCoordinatorStateChanged;
    }

    public bool IsRunning => _listener is { IsListening: true };
    public IReadOnlyList<string> ListeningUrls => _listeningUrls;
    public IReadOnlyList<string> McpEndpoints =>
        IsRunning && _coordinator.GetSnapshot().McpEnabled
            ? _listeningUrls.Select(u => $"{u}/mcp").ToList()
            : [];
    public string? LastError => _lastError;

    public event EventHandler? StatusChanged;

    public async Task ReconfigureAsync(
        bool enabled,
        int port,
        IReadOnlyList<string> bindAddresses,
        CancellationToken ct = default)
    {
        await _lifecycleLock.WaitAsync(ct);
        try
        {
            if (_disposed)
            {
                return;
            }

            await StopInternalAsync();

            if (!enabled)
            {
                _lastError = null;
                _listeningUrls = [];
                StatusChanged?.Invoke(this, EventArgs.Empty);
                return;
            }

            if (port is < AppConfiguration.MinWebUiPort or > AppConfiguration.MaxWebUiPort)
            {
                _lastError = $"Invalid Web UI port: {port}.";
                _logger.LogError("Cannot start Web UI: {Error}", _lastError);
                StatusChanged?.Invoke(this, EventArgs.Empty);
                return;
            }

            var resolvedIps = InternalNetworkGuard.ResolveBindAddresses(
                bindAddresses,
                _localIpDiscovery,
                warning => _logger.LogWarning("{Warning}", warning));

            if (resolvedIps.Count == 0)
            {
                _lastError = "No valid internal IP addresses are configured for the Web UI.";
                _logger.LogError("Cannot start Web UI: {Error}", _lastError);
                StatusChanged?.Invoke(this, EventArgs.Empty);
                return;
            }

            var (listener, boundIps, bindError) = TryStartListener(resolvedIps, port);
            if (listener is null || boundIps.Count == 0)
            {
                _lastError = bindError ?? $"Could not bind Web UI on port {port}.";
                _logger.LogError("Failed to start Web UI: {Error}", _lastError);
                StatusChanged?.Invoke(this, EventArgs.Empty);
                return;
            }

            _listener = listener;
            _allowedHosts = InternalNetworkGuard.BuildAllowedHosts(boundIps);
            _listeningUrls = boundIps
                .OrderBy(ip => IPAddress.IsLoopback(ip) ? 1 : 0) // Display LAN URL first, loopback second
                .Select(ip => InternalNetworkGuard.FormatDisplayUrl(ip, port))
                .ToList();
            _lastError = bindError; // Preserve partial-bind warning if some explicit IP wasn't available

            _serverCts = new CancellationTokenSource();
            var serverToken = _serverCts.Token;
            _acceptLoopTask = Task.Run(() => AcceptLoopAsync(listener, serverToken), CancellationToken.None);

            _logger.LogInformation("Web UI listening on {Urls}", string.Join(", ", _listeningUrls));
            StatusChanged?.Invoke(this, EventArgs.Empty);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task StopAsync()
    {
        await _lifecycleLock.WaitAsync();
        try
        {
            await StopInternalAsync();
            _lastError = null;
            _listeningUrls = [];
        }
        finally
        {
            _lifecycleLock.Release();
        }

        StatusChanged?.Invoke(this, EventArgs.Empty);
    }

    private (HttpListener? Listener, List<IPAddress> BoundIps, string? Error) TryStartListener(
        IReadOnlyList<IPAddress> targetIps,
        int port)
    {
        // Fast path: try starting with all target internal IPs together.
        var listener = new HttpListener();
        try
        {
            foreach (var ip in targetIps)
            {
                listener.Prefixes.Add(InternalNetworkGuard.FormatListenerPrefix(ip, port));
            }

            listener.Start();
            return (listener, targetIps.ToList(), null);
        }
        catch (HttpListenerException ex)
        {
            listener.Close();
            _logger.LogWarning(ex, "Bulk Web UI bind on port {Port} failed; retrying per internal IP", port);
        }

        // Resilient path: probe each IP individually so an unavailable explicit IP (for
        // example a NIC that is currently disconnected) does not prevent loopback or
        // other internal IPs from starting.
        var workingIps = new List<IPAddress>();
        var skippedErrors = new List<string>();

        foreach (var ip in targetIps)
        {
            var probe = new HttpListener();
            try
            {
                probe.Prefixes.Add(InternalNetworkGuard.FormatListenerPrefix(ip, port));
                probe.Start();
                workingIps.Add(ip);
            }
            catch (HttpListenerException ex)
            {
                skippedErrors.Add($"{ip}:{port} ({ex.Message})");
                _logger.LogWarning(ex, "Could not bind Web UI on {Ip}:{Port}", ip, port);
            }
            finally
            {
                probe.Close();
            }
        }

        if (workingIps.Count == 0)
        {
            return (null, [], $"Could not bind port {port}: {string.Join("; ", skippedErrors)}");
        }

        var finalListener = new HttpListener();
        try
        {
            foreach (var ip in workingIps)
            {
                finalListener.Prefixes.Add(InternalNetworkGuard.FormatListenerPrefix(ip, port));
            }

            finalListener.Start();
            var partialWarning = skippedErrors.Count > 0
                ? $"Skipped unavailable bind(s): {string.Join("; ", skippedErrors)}"
                : null;
            return (finalListener, workingIps, partialWarning);
        }
        catch (HttpListenerException ex)
        {
            finalListener.Close();
            return (null, [], $"Could not bind port {port}: {ex.Message}");
        }
    }

    private async Task StopInternalAsync()
    {
        _mcpHandler.DisconnectAllClients();
        foreach (var (_, channel) in _sseClients)
        {
            channel.Writer.TryComplete();
        }
        _sseClients.Clear();

        var cts = _serverCts;
        _serverCts = null;
        if (cts is not null)
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
            cts.Dispose();
        }

        var listener = _listener;
        _listener = null;
        if (listener is not null)
        {
            try
            {
                listener.Stop();
            }
            catch (ObjectDisposedException) { }
            catch (HttpListenerException) { }

            try
            {
                listener.Close();
            }
            catch { }
        }

        var acceptTask = _acceptLoopTask;
        _acceptLoopTask = null;
        if (acceptTask is not null)
        {
            try
            {
                await acceptTask.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch
            {
                // Ignore cancellation/timeout during shutdown.
            }
        }
    }

    private async Task AcceptLoopAsync(HttpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && listener.IsListening)
        {
            HttpListenerContext context;
            try
            {
                context = await listener.GetContextAsync();
            }
            catch (HttpListenerException) when (ct.IsCancellationRequested || !listener.IsListening)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error accepting Web UI HTTP connection");
                continue;
            }

            _ = Task.Run(() => HandleRequestAsync(context, ct), CancellationToken.None);
        }
    }

    private async Task HandleRequestAsync(HttpListenerContext context, CancellationToken ct)
    {
        var request = context.Request;
        var response = context.Response;

        try
        {
            ApplySecurityHeaders(response);

            // 1. Strict internal client IP check (defense in depth against WAN traffic).
            var remoteIp = request.RemoteEndPoint?.Address;
            if (remoteIp is null || !InternalNetworkGuard.IsInternalIpAddress(remoteIp))
            {
                _logger.LogWarning("Rejected Web UI request from non-internal IP {RemoteIp}", remoteIp);
                await WriteJsonAsync(response, HttpStatusCode.Forbidden, new { error = "Access is restricted to internal network addresses." }, ct);
                return;
            }

            // 2. Strict Host header check (blocks DNS rebinding from external domains).
            if (!InternalNetworkGuard.IsAllowedHostHeader(request.UserHostName, _allowedHosts))
            {
                _logger.LogWarning("Rejected Web UI request with disallowed Host header '{Host}'", request.UserHostName);
                await WriteJsonAsync(response, HttpStatusCode.Forbidden, new { error = "Host header is not allowed." }, ct);
                return;
            }

            var method = request.HttpMethod.ToUpperInvariant();
            var path = (request.Url?.AbsolutePath ?? "/").TrimEnd('/');
            if (string.IsNullOrEmpty(path))
            {
                path = "/";
            }

            // 3. Reject cross-site mutating requests (blocks drive-by CSRF from external websites).
            if (method is "POST" or "PUT" or "DELETE" or "PATCH")
            {
                if (!InternalNetworkGuard.IsAllowedMutationOrigin(
                        request.Headers["Origin"],
                        request.Headers["Sec-Fetch-Site"],
                        _allowedHosts))
                {
                    _logger.LogWarning("Rejected cross-site {Method} {Path} from Origin '{Origin}'",
                        method, path, request.Headers["Origin"]);
                    await WriteJsonAsync(response, HttpStatusCode.Forbidden, new { error = "Cross-site requests are not allowed." }, ct);
                    return;
                }
            }

            // MCP Streamable HTTP endpoint (/mcp)
            if (string.Equals(path, "/mcp", StringComparison.OrdinalIgnoreCase))
            {
                await _mcpHandler.HandleHttpAsync(context, ct);
                return;
            }

            // Static embedded assets
            if (method == "GET")
            {
                switch (path)
                {
                    case "/":
                    case "/index.html":
                        await WriteEmbeddedAssetAsync(response, "index.html", "text/html; charset=utf-8", ct);
                        return;
                    case "/styles.css":
                        await WriteEmbeddedAssetAsync(response, "styles.css", "text/css; charset=utf-8", ct);
                        return;
                    case "/app.js":
                        await WriteEmbeddedAssetAsync(response, "app.js", "application/javascript; charset=utf-8", ct);
                        return;
                    case "/api/state":
                        await WriteJsonAsync(response, HttpStatusCode.OK, BuildWebStatePayload(_coordinator.GetSnapshot()), ct);
                        return;
                    case "/api/events":
                        await HandleSseAsync(response, ct);
                        return;
                    case "/api/fs":
                        await HandleFileSystemBrowseAsync(request, response, ct);
                        return;
                }
            }

            // Global actions & settings
            if (method == "POST")
            {
                switch (path)
                {
                    case "/api/apps":
                        await HandleAddAppAsync(request, response, ct);
                        return;
                    case "/api/apps/start-all":
                        await _coordinator.StartAllAsync(ct);
                        await WriteJsonAsync(response, HttpStatusCode.OK, BuildWebStatePayload(_coordinator.GetSnapshot()), ct);
                        return;
                    case "/api/apps/stop-all":
                        await _coordinator.StopAllAsync(ct);
                        await WriteJsonAsync(response, HttpStatusCode.OK, BuildWebStatePayload(_coordinator.GetSnapshot()), ct);
                        return;
                    case "/api/apps/pause-all":
                        await _coordinator.PauseAllAsync(ct);
                        await WriteJsonAsync(response, HttpStatusCode.OK, BuildWebStatePayload(_coordinator.GetSnapshot()), ct);
                        return;
                    case "/api/apps/resume-all":
                        await _coordinator.ResumeAllAsync(ct);
                        await WriteJsonAsync(response, HttpStatusCode.OK, BuildWebStatePayload(_coordinator.GetSnapshot()), ct);
                        return;
                    case "/api/settings/auto-restart-paused":
                        await HandleSetAutoRestartPausedAsync(request, response, ct);
                        return;
                }
            }

            // Per-app routes: /api/apps/{id}[/{action}]
            if (path.StartsWith("/api/apps/", StringComparison.OrdinalIgnoreCase))
            {
                var segments = path["/api/apps/".Length..].Split('/', StringSplitOptions.RemoveEmptyEntries);
                if (segments.Length >= 1 && Guid.TryParse(segments[0], out var appId))
                {
                    if (segments.Length == 1)
                    {
                        if (method == "PUT")
                        {
                            await HandleUpdateAppAsync(appId, request, response, ct);
                            return;
                        }
                        if (method == "DELETE")
                        {
                            var removeResult = await _coordinator.RemoveAppAsync(appId, ct);
                            await WriteActionResultAsync(response, removeResult, ct);
                            return;
                        }
                    }
                    else if (segments.Length == 2)
                    {
                        var action = segments[1].ToLowerInvariant();
                        if (method == "POST")
                        {
                            var result = action switch
                            {
                                "start" => await _coordinator.StartAppAsync(appId, ct),
                                "stop" => await _coordinator.StopAppAsync(appId, ct),
                                "pause" => await _coordinator.PauseAppAsync(appId, ct),
                                "resume" => await _coordinator.ResumeAppAsync(appId, ct),
                                _ => (Infrastructure.Result?)null
                            };

                            if (result.HasValue)
                            {
                                await WriteActionResultAsync(response, result.Value, ct);
                                return;
                            }
                        }
                        else if (action == "history")
                        {
                            if (method == "GET")
                            {
                                var maxEntries = 500;
                                if (int.TryParse(request.QueryString["maxEntries"], out var parsedMax) && parsedMax > 0)
                                {
                                    maxEntries = Math.Min(parsedMax, 2000);
                                }

                                var history = await _coordinator.GetHistoryAsync(appId, maxEntries, ct);
                                await WriteJsonAsync(response, HttpStatusCode.OK, new { events = history }, ct);
                                return;
                            }
                            if (method == "DELETE")
                            {
                                await _coordinator.ClearHistoryAsync(appId, ct);
                                await WriteJsonAsync(response, HttpStatusCode.OK, new { cleared = true }, ct);
                                return;
                            }
                        }
                    }
                }
            }

            await WriteJsonAsync(response, HttpStatusCode.NotFound, new { error = "Not found." }, ct);
        }
        catch (OperationCanceledException)
        {
            // Server shutting down or client disconnected.
        }
        catch (HttpListenerException)
        {
            // Client closed connection early.
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unhandled error serving Web UI request {Method} {Url}", request.HttpMethod, request.RawUrl);
            try
            {
                await WriteJsonAsync(response, HttpStatusCode.InternalServerError, new { error = "Internal server error." }, CancellationToken.None);
            }
            catch
            {
                // Response already committed or closed.
            }
        }
        finally
        {
            try
            {
                response.Close();
            }
            catch
            {
                // Already closed.
            }
        }
    }

    private async Task HandleAddAppAsync(HttpListenerRequest request, HttpListenerResponse response, CancellationToken ct)
    {
        var dto = await ReadJsonBodyAsync<AppUpsertRequest>(request, ct);
        if (dto is null)
        {
            await WriteJsonAsync(response, HttpStatusCode.BadRequest, new { error = "Invalid JSON payload." }, ct);
            return;
        }

        var config = new ManagedAppConfig
        {
            Id = Guid.NewGuid(),
            DisplayName = dto.DisplayName ?? string.Empty,
            FilePath = dto.FilePath ?? string.Empty,
            AppType = AppType.Exe, // Resolved from FilePath inside coordinator
            Arguments = dto.Arguments,
            WorkingDirectory = dto.WorkingDirectory ?? string.Empty,
            IsPaused = dto.IsPaused ?? false,
            UsePowerShellBypass = dto.UsePowerShellBypass ?? false,
            RestartDelaySeconds = dto.RestartDelaySeconds ?? 2,
            ScheduledRestartEnabled = dto.ScheduledRestartEnabled ?? false,
            ScheduledRestartIntervalHours = dto.ScheduledRestartIntervalHours ?? 24,
            ScheduledRestartMethod = dto.ScheduledRestartMethod ?? ScheduledRestartMethod.ForceKill,
            GracefulShutdownCommand = dto.GracefulShutdownCommand
        };

        var result = await _coordinator.AddAppAsync(config, ct);
        if (!result.IsSuccess || result.Value is null)
        {
            await WriteJsonAsync(response, HttpStatusCode.BadRequest, new { error = result.Error }, ct);
            return;
        }

        await WriteJsonAsync(response, HttpStatusCode.Created, result.Value, ct);
    }

    private async Task HandleUpdateAppAsync(Guid appId, HttpListenerRequest request, HttpListenerResponse response, CancellationToken ct)
    {
        var dto = await ReadJsonBodyAsync<AppUpsertRequest>(request, ct);
        if (dto is null)
        {
            await WriteJsonAsync(response, HttpStatusCode.BadRequest, new { error = "Invalid JSON payload." }, ct);
            return;
        }

        var config = new ManagedAppConfig
        {
            Id = appId,
            DisplayName = dto.DisplayName ?? string.Empty,
            FilePath = dto.FilePath ?? string.Empty,
            AppType = AppType.Exe,
            Arguments = dto.Arguments,
            WorkingDirectory = dto.WorkingDirectory ?? string.Empty,
            UsePowerShellBypass = dto.UsePowerShellBypass ?? false,
            RestartDelaySeconds = dto.RestartDelaySeconds ?? 2,
            ScheduledRestartEnabled = dto.ScheduledRestartEnabled ?? false,
            ScheduledRestartIntervalHours = dto.ScheduledRestartIntervalHours ?? 24,
            ScheduledRestartMethod = dto.ScheduledRestartMethod ?? ScheduledRestartMethod.ForceKill,
            GracefulShutdownCommand = dto.GracefulShutdownCommand
        };

        var result = await _coordinator.UpdateAppAsync(config, ct);
        if (!result.IsSuccess || result.Value is null)
        {
            var status = result.Error?.Contains("not found", StringComparison.OrdinalIgnoreCase) == true
                ? HttpStatusCode.NotFound
                : HttpStatusCode.BadRequest;
            await WriteJsonAsync(response, status, new { error = result.Error }, ct);
            return;
        }

        await WriteJsonAsync(response, HttpStatusCode.OK, result.Value, ct);
    }

    private async Task HandleSetAutoRestartPausedAsync(HttpListenerRequest request, HttpListenerResponse response, CancellationToken ct)
    {
        var dto = await ReadJsonBodyAsync<PauseToggleRequest>(request, ct);
        if (dto is null)
        {
            await WriteJsonAsync(response, HttpStatusCode.BadRequest, new { error = "Invalid JSON payload." }, ct);
            return;
        }

        await _coordinator.SetAutoRestartPausedAsync(dto.Paused, ct);
        await WriteJsonAsync(response, HttpStatusCode.OK, BuildWebStatePayload(_coordinator.GetSnapshot()), ct);
    }

    private async Task HandleFileSystemBrowseAsync(HttpListenerRequest request, HttpListenerResponse response, CancellationToken ct)
    {
        var requestedPath = request.QueryString["path"]?.Trim();
        var directoriesOnly = string.Equals(request.QueryString["mode"], "dir", StringComparison.OrdinalIgnoreCase);

        var browse = BrowseFileSystem(requestedPath, directoriesOnly);
        if (!browse.IsSuccess)
        {
            await WriteJsonAsync(response, browse.StatusCode, new { error = browse.Error }, ct);
            return;
        }

        await WriteJsonAsync(response, HttpStatusCode.OK, new
        {
            currentPath = browse.CurrentPath,
            parentPath = browse.ParentPath,
            entries = browse.Entries
        }, ct);
    }

    private static BrowseResult BrowseFileSystem(string? requestedPath, bool directoriesOnly)
    {
        if (string.IsNullOrWhiteSpace(requestedPath))
        {
            var drives = DriveInfo.GetDrives()
                .Where(d => d.IsReady)
                .Select(d => new FileSystemEntry(d.Name, d.Name, IsDirectory: true))
                .ToList();

            return new BrowseResult(true, HttpStatusCode.OK, string.Empty, null, drives);
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(requestedPath.Trim());
        }
        catch (Exception ex)
        {
            return new BrowseResult(false, HttpStatusCode.BadRequest, string.Empty, null, [], $"Invalid path: {ex.Message}");
        }

        if (!Directory.Exists(fullPath))
        {
            return new BrowseResult(false, HttpStatusCode.NotFound, string.Empty, null, [], $"Directory not found: {fullPath}");
        }

        try
        {
            var entries = new List<FileSystemEntry>();
            var dirInfo = new DirectoryInfo(fullPath);

            foreach (var dir in dirInfo.EnumerateDirectories().OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase))
            {
                if ((dir.Attributes & FileAttributes.System) != 0)
                {
                    continue;
                }
                entries.Add(new FileSystemEntry(dir.Name, dir.FullName, IsDirectory: true));
            }

            if (!directoriesOnly)
            {
                foreach (var file in dirInfo.EnumerateFiles().OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase))
                {
                    if (SupportedBrowseExtensions.Contains(file.Extension))
                    {
                        entries.Add(new FileSystemEntry(file.Name, file.FullName, IsDirectory: false));
                    }
                }
            }

            var parent = dirInfo.Parent?.FullName ?? string.Empty;
            return new BrowseResult(true, HttpStatusCode.OK, fullPath, parent, entries);
        }
        catch (UnauthorizedAccessException)
        {
            return new BrowseResult(false, HttpStatusCode.Forbidden, string.Empty, null, [], $"Access denied: {fullPath}");
        }
        catch (Exception ex)
        {
            return new BrowseResult(false, HttpStatusCode.BadRequest, string.Empty, null, [], ex.Message);
        }
    }

    private async Task HandleSseAsync(HttpListenerResponse response, CancellationToken ct)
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
            // Push initial state immediately
            var initial = JsonSerializer.Serialize(BuildWebStatePayload(_coordinator.GetSnapshot()), JsonOptions);
            await WriteSseFrameAsync(response.OutputStream, $"event: state\ndata: {initial}\n\n", ct);

            while (!ct.IsCancellationRequested)
            {
                using var keepAliveCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                keepAliveCts.CancelAfter(SseKeepAliveInterval);

                try
                {
                    if (await channel.Reader.WaitToReadAsync(keepAliveCts.Token))
                    {
                        while (channel.Reader.TryRead(out var payload))
                        {
                            await WriteSseFrameAsync(response.OutputStream, $"event: state\ndata: {payload}\n\n", ct);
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

    private static async Task WriteSseFrameAsync(Stream output, string frame, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(frame);
        await output.WriteAsync(bytes, ct);
        await output.FlushAsync(ct);
    }

    private void OnCoordinatorStateChanged(object? sender, AppStateSnapshot snapshot)
    {
        if (_sseClients.IsEmpty)
        {
            return;
        }

        var payload = JsonSerializer.Serialize(BuildWebStatePayload(snapshot), JsonOptions);
        foreach (var (_, channel) in _sseClients)
        {
            channel.Writer.TryWrite(payload);
        }
    }

    private object BuildWebStatePayload(AppStateSnapshot snapshot) => new
    {
        machineName = snapshot.MachineName,
        autoRestartPaused = snapshot.AutoRestartPaused,
        webUiPort = snapshot.WebUiPort,
        mcpEnabled = snapshot.McpEnabled,
        listeningUrls = _listeningUrls,
        mcpEndpoints = McpEndpoints,
        apps = snapshot.Apps
    };

    private async Task WriteActionResultAsync(
        HttpListenerResponse response,
        Infrastructure.Result result,
        CancellationToken ct)
    {
        if (!result.IsSuccess)
        {
            var status = result.Error?.Contains("not found", StringComparison.OrdinalIgnoreCase) == true
                ? HttpStatusCode.NotFound
                : HttpStatusCode.BadRequest;
            await WriteJsonAsync(response, status, new { error = result.Error }, ct);
            return;
        }

        await WriteJsonAsync(response, HttpStatusCode.OK, BuildWebStatePayload(_coordinator.GetSnapshot()), ct);
    }

    private static async Task<T?> ReadJsonBodyAsync<T>(HttpListenerRequest request, CancellationToken ct)
    {
        if (!request.HasEntityBody)
        {
            return default;
        }

        if (request.ContentLength64 > MaxRequestBodyBytes)
        {
            return default;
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
                return default;
            }

            buffer.Write(chunk, 0, read);
        }

        buffer.Position = 0;
        try
        {
            return await JsonSerializer.DeserializeAsync<T>(buffer, JsonOptions, ct);
        }
        catch (JsonException)
        {
            return default;
        }
    }

    private static async Task WriteEmbeddedAssetAsync(
        HttpListenerResponse response,
        string assetName,
        string contentType,
        CancellationToken ct)
    {
        var resourceName = $"AlwaysRun.WebUi.Assets.{assetName}";
        await using var stream = typeof(WebUiService).Assembly.GetManifestResourceStream(resourceName);
        if (stream is null)
        {
            response.StatusCode = (int)HttpStatusCode.NotFound;
            return;
        }

        response.StatusCode = (int)HttpStatusCode.OK;
        response.ContentType = contentType;
        response.Headers["Cache-Control"] = "no-cache";
        response.ContentLength64 = stream.Length;
        await stream.CopyToAsync(response.OutputStream, ct);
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

    private static void ApplySecurityHeaders(HttpListenerResponse response)
    {
        response.Headers["X-Content-Type-Options"] = "nosniff";
        response.Headers["X-Frame-Options"] = "DENY";
        response.Headers["Referrer-Policy"] = "no-referrer";
        response.Headers["Content-Security-Policy"] =
            "default-src 'self'; style-src 'self'; script-src 'self'; connect-src 'self'; img-src 'self' data:; frame-ancestors 'none'";
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _coordinator.StateChanged -= OnCoordinatorStateChanged;
        _mcpHandler.Dispose();
        StopInternalAsync().GetAwaiter().GetResult();
        _lifecycleLock.Dispose();
    }

    private sealed record AppUpsertRequest
    {
        public string? DisplayName { get; init; }
        public string? FilePath { get; init; }
        public string? Arguments { get; init; }
        public string? WorkingDirectory { get; init; }
        public bool? IsPaused { get; init; }
        public bool? UsePowerShellBypass { get; init; }
        public int? RestartDelaySeconds { get; init; }
        public bool? ScheduledRestartEnabled { get; init; }
        public int? ScheduledRestartIntervalHours { get; init; }
        public ScheduledRestartMethod? ScheduledRestartMethod { get; init; }
        public string? GracefulShutdownCommand { get; init; }
    }

    private sealed record PauseToggleRequest
    {
        public bool Paused { get; init; }
    }
}
