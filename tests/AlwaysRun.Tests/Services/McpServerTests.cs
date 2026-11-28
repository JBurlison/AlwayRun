using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using AlwaysRun.Infrastructure;
using AlwaysRun.Models;
using AlwaysRun.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AlwaysRun.Tests.Services;

public sealed class McpServerTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _configPath;
    private readonly string _historyDir;
    private readonly string _sampleBat;

    public McpServerTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"AlwaysRun-McpTests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _configPath = Path.Combine(_tempDir, "config.json");
        _historyDir = Path.Combine(_tempDir, "history");
        _sampleBat = Path.Combine(_tempDir, "game-server.bat");
        File.WriteAllText(_sampleBat, "@echo off\r\necho running\r\n");
    }

    private static int GetFreeLoopbackPort()
    {
        using var socket = new TcpListener(IPAddress.Loopback, 0);
        socket.Start();
        return ((IPEndPoint)socket.LocalEndpoint).Port;
    }

    private (AppCoordinator Coordinator, WebUiService WebUi, FakeProcessMonitor Monitor) CreateStack()
    {
        var configService = new ConfigService(NullLogger<ConfigService>.Instance, _configPath);
        var monitor = new FakeProcessMonitor();
        var recovery = new RecoveryLogService(NullLogger<RecoveryLogService>.Instance, _historyDir);
        var validator = new ValidationService(NullLogger<ValidationService>.Instance);

        var coordinator = new AppCoordinator(
            configService,
            monitor,
            new FakeAutoStart(),
            recovery,
            validator,
            NullLogger<AppCoordinator>.Instance);

        var webUi = new WebUiService(
            coordinator,
            NullLogger<WebUiService>.Instance,
            localIpDiscovery: () => [IPAddress.Loopback]);

        return (coordinator, webUi, monitor);
    }

    private static async Task<(HttpResponseMessage Response, JsonElement Body)> PostRpcAsync(
        HttpClient http,
        object payload,
        string? sessionId = null)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = JsonContent.Create(payload)
        };
        req.Headers.Add("Accept", "application/json, text/event-stream");
        if (!string.IsNullOrEmpty(sessionId))
        {
            req.Headers.Add("MCP-Session-Id", sessionId);
        }

        var resp = await http.SendAsync(req);
        var text = await resp.Content.ReadAsStringAsync();
        var json = string.IsNullOrWhiteSpace(text) ? default : JsonDocument.Parse(text).RootElement.Clone();
        return (resp, json);
    }

    [Fact]
    public async Task McpEndpoint_SupportsInitializeToolsLifecycleResourcesAndBatch()
    {
        var (coordinator, webUi, monitor) = CreateStack();
        using var _c = coordinator;
        using var _w = webUi;

        await coordinator.InitializeAsync();
        var port = GetFreeLoopbackPort();
        await webUi.ReconfigureAsync(true, port, ["127.0.0.1"]);

        Assert.Single(webUi.McpEndpoints);
        Assert.EndsWith("/mcp", webUi.McpEndpoints[0]);

        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };

        // 1. Initialize handshake
        var (initResp, initBody) = await PostRpcAsync(http, new
        {
            jsonrpc = "2.0",
            id = 1,
            method = "initialize",
            @params = new
            {
                protocolVersion = "2025-06-18",
                capabilities = new { },
                clientInfo = new { name = "test-agent", version = "1.0" }
            }
        });

        Assert.Equal(HttpStatusCode.OK, initResp.StatusCode);
        var sessionId = initResp.Headers.GetValues("MCP-Session-Id").Single();
        Assert.False(string.IsNullOrWhiteSpace(sessionId));
        Assert.Equal("2025-06-18", initBody.GetProperty("result").GetProperty("protocolVersion").GetString());
        Assert.Equal("AlwaysRun", initBody.GetProperty("result").GetProperty("serverInfo").GetProperty("name").GetString());

        // 2. Notification -> 202 Accepted
        var (notifResp, _) = await PostRpcAsync(http, new
        {
            jsonrpc = "2.0",
            method = "notifications/initialized"
        }, sessionId);
        Assert.Equal(HttpStatusCode.Accepted, notifResp.StatusCode);

        // 3. Batch ping + tools/list
        var (batchResp, batchBody) = await PostRpcAsync(http, new object[]
        {
            new { jsonrpc = "2.0", id = 2, method = "ping" },
            new { jsonrpc = "2.0", id = 3, method = "tools/list" }
        }, sessionId);
        Assert.Equal(HttpStatusCode.OK, batchResp.StatusCode);
        Assert.Equal(JsonValueKind.Array, batchBody.ValueKind);
        Assert.Equal(2, batchBody.GetArrayLength());

        var tools = batchBody[1].GetProperty("result").GetProperty("tools");
        var toolNames = tools.EnumerateArray().Select(t => t.GetProperty("name").GetString()).ToList();
        Assert.Contains("alwaysrun_get_status", toolNames);
        Assert.Contains("alwaysrun_add_app", toolNames);
        Assert.Contains("alwaysrun_update_app", toolNames);
        Assert.Contains("alwaysrun_restart_app", toolNames);
        Assert.Contains("alwaysrun_browse_files", toolNames);
        Assert.Equal(18, toolNames.Count);

        // 4. Add app via MCP tool
        var (_, addBody) = await PostRpcAsync(http, new
        {
            jsonrpc = "2.0",
            id = 4,
            method = "tools/call",
            @params = new
            {
                name = "alwaysrun_add_app",
                arguments = new
                {
                    displayName = "GameServer",
                    filePath = _sampleBat,
                    arguments = "--port 25565",
                    workingDirectory = _tempDir,
                    restartDelaySeconds = 5,
                    scheduledRestartEnabled = true,
                    scheduledRestartIntervalHours = 12,
                    scheduledRestartMethod = "ctrlCThenY"
                }
            }
        }, sessionId);

        var addResult = addBody.GetProperty("result");
        Assert.False(addResult.GetProperty("isError").GetBoolean());
        var appId = addResult.GetProperty("structuredContent").GetProperty("app").GetProperty("id").GetGuid();
        Assert.Single(coordinator.GetSnapshot().Apps);

        // 5. Partial update by displayName (must preserve arguments & workingDirectory!)
        var (_, updateBody) = await PostRpcAsync(http, new
        {
            jsonrpc = "2.0",
            id = 5,
            method = "tools/call",
            @params = new
            {
                name = "alwaysrun_update_app",
                arguments = new
                {
                    displayName = "gameserver",
                    restartDelaySeconds = 15
                }
            }
        }, sessionId);

        Assert.False(updateBody.GetProperty("result").GetProperty("isError").GetBoolean());
        var updatedApp = coordinator.GetSnapshot().Apps[0];
        Assert.Equal(15, updatedApp.RestartDelaySeconds);
        Assert.Equal("--port 25565", updatedApp.Arguments);
        Assert.Equal(_tempDir, updatedApp.WorkingDirectory);

        // 6. Pause, restart (auto-resumes), stop, global pause
        var (_, pauseBody) = await PostRpcAsync(http, new
        {
            jsonrpc = "2.0",
            id = 6,
            method = "tools/call",
            @params = new { name = "alwaysrun_pause_app", arguments = new { displayName = "GameServer" } }
        }, sessionId);
        Assert.False(pauseBody.GetProperty("result").GetProperty("isError").GetBoolean());
        Assert.True(coordinator.GetSnapshot().Apps[0].IsPaused);

        var (_, restartBody) = await PostRpcAsync(http, new
        {
            jsonrpc = "2.0",
            id = 7,
            method = "tools/call",
            @params = new { name = "alwaysrun_restart_app", arguments = new { appId = appId.ToString() } }
        }, sessionId);
        Assert.False(restartBody.GetProperty("result").GetProperty("isError").GetBoolean());
        Assert.Equal(AppStatus.Running, monitor.GetStatus(appId));

        var (_, globalPauseBody) = await PostRpcAsync(http, new
        {
            jsonrpc = "2.0",
            id = 8,
            method = "tools/call",
            @params = new { name = "alwaysrun_set_global_pause", arguments = new { paused = true } }
        }, sessionId);
        Assert.False(globalPauseBody.GetProperty("result").GetProperty("isError").GetBoolean());
        Assert.True(coordinator.GetSnapshot().AutoRestartPaused);

        // 7. Browse files tool
        var (_, browseBody) = await PostRpcAsync(http, new
        {
            jsonrpc = "2.0",
            id = 9,
            method = "tools/call",
            @params = new { name = "alwaysrun_browse_files", arguments = new { path = _tempDir } }
        }, sessionId);
        Assert.False(browseBody.GetProperty("result").GetProperty("isError").GetBoolean());
        Assert.Contains("game-server.bat", browseBody.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString());

        // 8. Resources: list, templates, read state + app + history
        var (_, resListBody) = await PostRpcAsync(http, new { jsonrpc = "2.0", id = 10, method = "resources/list" }, sessionId);
        Assert.Equal(2, resListBody.GetProperty("result").GetProperty("resources").GetArrayLength());

        var (_, tmplBody) = await PostRpcAsync(http, new { jsonrpc = "2.0", id = 11, method = "resources/templates/list" }, sessionId);
        Assert.Equal(2, tmplBody.GetProperty("result").GetProperty("resourceTemplates").GetArrayLength());

        var (_, readStateBody) = await PostRpcAsync(http, new
        {
            jsonrpc = "2.0",
            id = 12,
            method = "resources/read",
            @params = new { uri = "alwaysrun://state" }
        }, sessionId);
        Assert.Contains("GameServer", readStateBody.GetProperty("result").GetProperty("contents")[0].GetProperty("text").GetString());

        var (_, readHistoryBody) = await PostRpcAsync(http, new
        {
            jsonrpc = "2.0",
            id = 13,
            method = "resources/read",
            @params = new { uri = $"alwaysrun://apps/{appId}/history" }
        }, sessionId);
        Assert.Contains("GameServer", readHistoryBody.GetProperty("result").GetProperty("contents")[0].GetProperty("text").GetString());

        // 9. Error handling: missing app -> tool isError=true; unknown tool -> JSON-RPC -32602
        var (_, missingAppBody) = await PostRpcAsync(http, new
        {
            jsonrpc = "2.0",
            id = 14,
            method = "tools/call",
            @params = new { name = "alwaysrun_get_app", arguments = new { displayName = "DoesNotExist" } }
        }, sessionId);
        Assert.True(missingAppBody.GetProperty("result").GetProperty("isError").GetBoolean());

        var (_, unknownToolBody) = await PostRpcAsync(http, new
        {
            jsonrpc = "2.0",
            id = 15,
            method = "tools/call",
            @params = new { name = "alwaysrun_nope", arguments = new { } }
        }, sessionId);
        Assert.Equal(-32602, unknownToolBody.GetProperty("error").GetProperty("code").GetInt32());

        // 10. Remove app via MCP tool
        var (_, removeBody) = await PostRpcAsync(http, new
        {
            jsonrpc = "2.0",
            id = 16,
            method = "tools/call",
            @params = new { name = "alwaysrun_remove_app", arguments = new { displayName = "GameServer" } }
        }, sessionId);
        Assert.False(removeBody.GetProperty("result").GetProperty("isError").GetBoolean());
        Assert.Empty(coordinator.GetSnapshot().Apps);

        // 11. Session termination via DELETE /mcp
        using var delReq = new HttpRequestMessage(HttpMethod.Delete, "/mcp");
        delReq.Headers.Add("MCP-Session-Id", sessionId);
        var delResp = await http.SendAsync(delReq);
        Assert.Equal(HttpStatusCode.NoContent, delResp.StatusCode);
    }

    [Fact]
    public async Task McpEndpoint_RespectsMcpEnabledToggleAndBlocksExternalHostOrOrigin()
    {
        var (coordinator, webUi, _) = CreateStack();
        using var _c = coordinator;
        using var _w = webUi;

        await coordinator.InitializeAsync();
        var port = GetFreeLoopbackPort();
        await webUi.ReconfigureAsync(true, port, ["127.0.0.1"]);

        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };

        // Blocks DNS rebinding Host header on /mcp
        using var rebindReq = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = JsonContent.Create(new { jsonrpc = "2.0", id = 1, method = "ping" })
        };
        rebindReq.Headers.Host = $"evil.example.com:{port}";
        Assert.Equal(HttpStatusCode.Forbidden, (await http.SendAsync(rebindReq)).StatusCode);

        // Blocks cross-site Origin on /mcp
        using var csrfReq = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = JsonContent.Create(new { jsonrpc = "2.0", id = 1, method = "ping" })
        };
        csrfReq.Headers.Add("Origin", "https://evil.example.com");
        Assert.Equal(HttpStatusCode.Forbidden, (await http.SendAsync(csrfReq)).StatusCode);

        // Disabling MCP returns 404 on /mcp while Web UI stays reachable
        await coordinator.SetWebUiSettingsAsync(true, port, ["127.0.0.1"], mcpEnabled: false);
        Assert.Empty(webUi.McpEndpoints);

        var (disabledResp, _) = await PostRpcAsync(http, new { jsonrpc = "2.0", id = 1, method = "ping" });
        Assert.Equal(HttpStatusCode.NotFound, disabledResp.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/api/state")).StatusCode);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
            // Best-effort cleanup.
        }
    }

    private sealed class FakeProcessMonitor : IProcessMonitorService
    {
        private readonly Dictionary<Guid, AppStatus> _statuses = [];
        public event EventHandler<AppStatusChangedEventArgs>? StatusChanged;

        public Task InitializeAsync(IEnumerable<ManagedAppConfig> apps, CancellationToken ct = default) => Task.CompletedTask;
        public Task UpdateAppAsync(ManagedAppConfig app, CancellationToken ct = default)
        {
            _statuses.TryAdd(app.Id, app.IsPaused ? AppStatus.Paused : AppStatus.Stopped);
            return Task.CompletedTask;
        }
        public Task RemoveAppAsync(Guid appId, CancellationToken ct = default) { _statuses.Remove(appId); return Task.CompletedTask; }
        public Task StartAllAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task StopAllAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task SetAutoRestartPausedAsync(bool paused, CancellationToken ct = default) => Task.CompletedTask;
        public Task StartAsync(Guid appId, CancellationToken ct = default)
        {
            _statuses[appId] = AppStatus.Running;
            StatusChanged?.Invoke(this, AppStatusChangedEventArgs.FromStatus(appId, AppStatus.Running, DateTimeOffset.UtcNow));
            return Task.CompletedTask;
        }
        public Task StopAsync(Guid appId, CancellationToken ct = default)
        {
            _statuses[appId] = AppStatus.Stopped;
            StatusChanged?.Invoke(this, AppStatusChangedEventArgs.FromStatus(appId, AppStatus.Stopped, lastExitTime: DateTimeOffset.UtcNow));
            return Task.CompletedTask;
        }
        public Task PauseAsync(Guid appId, CancellationToken ct = default)
        {
            _statuses[appId] = AppStatus.Paused;
            StatusChanged?.Invoke(this, AppStatusChangedEventArgs.FromStatus(appId, AppStatus.Paused));
            return Task.CompletedTask;
        }
        public Task ResumeAsync(Guid appId, CancellationToken ct = default)
        {
            _statuses[appId] = AppStatus.Running;
            StatusChanged?.Invoke(this, AppStatusChangedEventArgs.FromStatus(appId, AppStatus.Running, DateTimeOffset.UtcNow));
            return Task.CompletedTask;
        }
        public AppStatus GetStatus(Guid appId) => _statuses.TryGetValue(appId, out var s) ? s : AppStatus.Stopped;
    }

    private sealed class FakeAutoStart : IAutoStartService
    {
        public ValueTask<Result> SetEnabledAsync(bool enabled, CancellationToken ct = default) => ValueTask.FromResult(Result.Success());
        public ValueTask<bool> IsEnabledAsync(CancellationToken ct = default) => ValueTask.FromResult(false);
    }
}
