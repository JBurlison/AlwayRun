using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json;
using AlwaysRun.Infrastructure;
using AlwaysRun.McpBridge;
using AlwaysRun.Models;
using AlwaysRun.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AlwaysRun.Tests.Services;

public sealed class McpBridgeTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _configPath;
    private readonly string _historyDir;
    private readonly string _sampleBat;

    public McpBridgeTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"AlwaysRun-McpBridgeTests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _configPath = Path.Combine(_tempDir, "config.json");
        _historyDir = Path.Combine(_tempDir, "history");
        _sampleBat = Path.Combine(_tempDir, "bridge-test.bat");
        File.WriteAllText(_sampleBat, "@echo off\r\necho ok\r\n");
    }

    private static int GetFreeLoopbackPort()
    {
        using var socket = new TcpListener(IPAddress.Loopback, 0);
        socket.Start();
        return ((IPEndPoint)socket.LocalEndpoint).Port;
    }

    [Theory]
    [InlineData(new string[] { }, null, "http://127.0.0.1:5080/mcp")]
    [InlineData(new[] { "http://10.0.0.166:5080" }, null, "http://10.0.0.166:5080/mcp")]
    [InlineData(new[] { "http://10.0.0.166:5080/mcp" }, null, "http://10.0.0.166:5080/mcp")]
    [InlineData(new[] { "--url", "10.0.0.166:5080" }, null, "http://10.0.0.166:5080/mcp")]
    [InlineData(new[] { "--url=http://10.0.0.166:5080/mcp" }, null, "http://10.0.0.166:5080/mcp")]
    [InlineData(new string[] { }, "http://10.0.0.166:5080", "http://10.0.0.166:5080/mcp")]
    public void TryResolveEndpoint_NormalizesUrlsAndDefaultsToMcpPath(string[] args, string? envUrl, string expected)
    {
        var ok = McpStdioBridge.TryResolveEndpoint(args, envUrl, out var uri, out var error);
        Assert.True(ok, error);
        Assert.Equal(expected, uri!.ToString());
    }

    [Fact]
    public void TryResolveEndpoint_RejectsNonHttpSchemes()
    {
        var ok = McpStdioBridge.TryResolveEndpoint(["ftp://10.0.0.166/mcp"], null, out _, out var error);
        Assert.False(ok);
        Assert.NotNull(error);
    }

    [Fact]
    public async Task StdioBridge_EndToEndForwardsInitializeToolsCallAndCleanupToAlwaysRun()
    {
        var configService = new ConfigService(NullLogger<ConfigService>.Instance, _configPath);
        var monitor = new StubMonitor();
        var recovery = new RecoveryLogService(NullLogger<RecoveryLogService>.Instance, _historyDir);
        using var coordinator = new AppCoordinator(
            configService,
            monitor,
            new StubAutoStart(),
            recovery,
            new ValidationService(NullLogger<ValidationService>.Instance),
            NullLogger<AppCoordinator>.Instance);

        using var webUi = new WebUiService(
            coordinator,
            NullLogger<WebUiService>.Instance,
            localIpDiscovery: () => [IPAddress.Loopback]);

        await coordinator.InitializeAsync();
        var port = GetFreeLoopbackPort();
        await webUi.ReconfigureAsync(true, port, ["127.0.0.1"]);

        var stdinPayload = string.Join('\n',
            JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = 1,
                method = "initialize",
                @params = new { protocolVersion = "2025-06-18", capabilities = new { }, clientInfo = new { name = "claude-desktop", version = "1.0" } }
            }),
            JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                method = "notifications/initialized"
            }),
            JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = 2,
                method = "tools/call",
                @params = new
                {
                    name = "alwaysrun_add_app",
                    arguments = new { displayName = "BridgeApp", filePath = _sampleBat, workingDirectory = _tempDir }
                }
            }),
            JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = 3,
                method = "tools/call",
                @params = new { name = "alwaysrun_get_status", arguments = new { } }
            }));

        using var input = new StringReader(stdinPayload);
        using var output = new StringWriter();
        using var error = new StringWriter();
        using var http = new HttpClient();

        var bridge = new McpStdioBridge(new Uri($"http://127.0.0.1:{port}/mcp"), http, input, output, error);
        await bridge.RunAsync();

        var outputLines = output.ToString()
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);

        // Expect 3 responses: id=1 (initialize), id=2 (add_app), id=3 (get_status); notification produces no stdout line.
        Assert.Equal(3, outputLines.Length);

        var r1 = JsonDocument.Parse(outputLines[0]).RootElement;
        Assert.Equal(1, r1.GetProperty("id").GetInt32());
        Assert.Equal("AlwaysRun", r1.GetProperty("result").GetProperty("serverInfo").GetProperty("name").GetString());

        var r2 = JsonDocument.Parse(outputLines[1]).RootElement;
        Assert.Equal(2, r2.GetProperty("id").GetInt32());
        Assert.False(r2.GetProperty("result").GetProperty("isError").GetBoolean());

        var r3 = JsonDocument.Parse(outputLines[2]).RootElement;
        Assert.Equal(3, r3.GetProperty("id").GetInt32());
        Assert.Contains("BridgeApp", r3.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString());

        Assert.Single(coordinator.GetSnapshot().Apps);
        Assert.Equal("BridgeApp", coordinator.GetSnapshot().Apps[0].DisplayName);
    }

    [Fact]
    public async Task StdioBridge_ReturnsJsonRpcErrorInsteadOfCrashingWhenServerIsOffline()
    {
        var closedPort = GetFreeLoopbackPort();
        var stdinPayload = JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 99, method = "ping" });

        using var input = new StringReader(stdinPayload);
        using var output = new StringWriter();
        using var error = new StringWriter();
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };

        var bridge = new McpStdioBridge(new Uri($"http://127.0.0.1:{closedPort}/mcp"), http, input, output, error);
        await bridge.RunAsync();

        var lines = output.ToString().Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        Assert.Single(lines);

        var resp = JsonDocument.Parse(lines[0]).RootElement;
        Assert.Equal(99, resp.GetProperty("id").GetInt32());
        Assert.Equal(-32000, resp.GetProperty("error").GetProperty("code").GetInt32());
        Assert.Contains("Could not reach AlwaysRun MCP server", resp.GetProperty("error").GetProperty("message").GetString());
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

    private sealed class StubMonitor : IProcessMonitorService
    {
        public event EventHandler<AppStatusChangedEventArgs>? StatusChanged { add { } remove { } }
        public Task InitializeAsync(IEnumerable<ManagedAppConfig> apps, CancellationToken ct = default) => Task.CompletedTask;
        public Task UpdateAppAsync(ManagedAppConfig app, CancellationToken ct = default) => Task.CompletedTask;
        public Task RemoveAppAsync(Guid appId, CancellationToken ct = default) => Task.CompletedTask;
        public Task StartAllAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task StopAllAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task SetAutoRestartPausedAsync(bool paused, CancellationToken ct = default) => Task.CompletedTask;
        public Task StartAsync(Guid appId, CancellationToken ct = default) => Task.CompletedTask;
        public Task StopAsync(Guid appId, CancellationToken ct = default) => Task.CompletedTask;
        public Task PauseAsync(Guid appId, CancellationToken ct = default) => Task.CompletedTask;
        public Task ResumeAsync(Guid appId, CancellationToken ct = default) => Task.CompletedTask;
        public AppStatus GetStatus(Guid appId) => AppStatus.Stopped;
    }

    private sealed class StubAutoStart : IAutoStartService
    {
        public ValueTask<Result> SetEnabledAsync(bool enabled, CancellationToken ct = default) => ValueTask.FromResult(Result.Success());
        public ValueTask<bool> IsEnabledAsync(CancellationToken ct = default) => ValueTask.FromResult(false);
    }
}
