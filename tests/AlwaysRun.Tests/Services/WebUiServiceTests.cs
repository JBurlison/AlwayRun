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

public sealed class WebUiServiceTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _configPath;
    private readonly string _historyDir;
    private readonly string _sampleBat;

    public WebUiServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"AlwaysRun-WebUiTests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _configPath = Path.Combine(_tempDir, "config.json");
        _historyDir = Path.Combine(_tempDir, "history");
        _sampleBat = Path.Combine(_tempDir, "worker.bat");
        File.WriteAllText(_sampleBat, "@echo off\r\necho hello\r\n");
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
        var autoStart = new FakeAutoStart();
        var recovery = new RecoveryLogService(NullLogger<RecoveryLogService>.Instance, _historyDir);
        var validator = new ValidationService(NullLogger<ValidationService>.Instance);

        var coordinator = new AppCoordinator(
            configService,
            monitor,
            autoStart,
            recovery,
            validator,
            NullLogger<AppCoordinator>.Instance);

        var webUi = new WebUiService(
            coordinator,
            NullLogger<WebUiService>.Instance,
            localIpDiscovery: () => [IPAddress.Loopback]);

        return (coordinator, webUi, monitor);
    }

    [Fact]
    public async Task WebUi_ServesAssetsCrudActionsHistoryBrowseAndSse()
    {
        var (coordinator, webUi, monitor) = CreateStack();
        using var _c = coordinator;
        using var _w = webUi;

        var init = await coordinator.InitializeAsync();
        Assert.True(init.IsSuccess);

        var port = GetFreeLoopbackPort();
        await webUi.ReconfigureAsync(enabled: true, port, ["127.0.0.1"]);

        Assert.True(webUi.IsRunning);
        Assert.Single(webUi.ListeningUrls);
        var baseUrl = webUi.ListeningUrls[0];

        using var http = new HttpClient { BaseAddress = new Uri(baseUrl) };

        // 1. Static embedded assets + security headers
        var htmlResp = await http.GetAsync("/");
        Assert.Equal(HttpStatusCode.OK, htmlResp.StatusCode);
        Assert.Equal("DENY", htmlResp.Headers.GetValues("X-Frame-Options").Single());
        Assert.Equal("nosniff", htmlResp.Headers.GetValues("X-Content-Type-Options").Single());
        var html = await htmlResp.Content.ReadAsStringAsync();
        Assert.Contains("AlwaysRun", html);

        var cssResp = await http.GetAsync("/styles.css");
        Assert.Equal(HttpStatusCode.OK, cssResp.StatusCode);
        var jsResp = await http.GetAsync("/app.js");
        Assert.Equal(HttpStatusCode.OK, jsResp.StatusCode);

        // 2. Add app via API -> rejected if invalid, accepted if valid
        var badAdd = await http.PostAsJsonAsync("/api/apps", new
        {
            displayName = "Bad",
            filePath = Path.Combine(_tempDir, "missing.exe"),
            restartDelaySeconds = 2
        });
        Assert.Equal(HttpStatusCode.BadRequest, badAdd.StatusCode);

        var addResp = await http.PostAsJsonAsync("/api/apps", new
        {
            displayName = "Worker",
            filePath = _sampleBat,
            workingDirectory = _tempDir,
            restartDelaySeconds = 5,
            scheduledRestartEnabled = true,
            scheduledRestartIntervalHours = 12,
            scheduledRestartMethod = "ctrlCThenY"
        });
        Assert.Equal(HttpStatusCode.Created, addResp.StatusCode);

        var createdJson = await addResp.Content.ReadFromJsonAsync<JsonElement>();
        var appId = createdJson.GetProperty("id").GetGuid();
        Assert.Single(coordinator.GetSnapshot().Apps);
        Assert.Equal("Worker", coordinator.GetSnapshot().Apps[0].DisplayName);

        // 3. Edit app via API
        var editResp = await http.PutAsJsonAsync($"/api/apps/{appId}", new
        {
            displayName = "Worker Renamed",
            filePath = _sampleBat,
            workingDirectory = _tempDir,
            restartDelaySeconds = 10,
            scheduledRestartEnabled = false,
            scheduledRestartIntervalHours = 24,
            scheduledRestartMethod = "forceKill"
        });
        Assert.Equal(HttpStatusCode.OK, editResp.StatusCode);
        Assert.Equal("Worker Renamed", coordinator.GetSnapshot().Apps[0].DisplayName);

        // 4. Lifecycle commands + global pause
        Assert.Equal(HttpStatusCode.OK, (await http.PostAsync($"/api/apps/{appId}/pause", null)).StatusCode);
        Assert.True(coordinator.GetSnapshot().Apps[0].IsPaused);

        Assert.Equal(HttpStatusCode.OK, (await http.PostAsync($"/api/apps/{appId}/resume", null)).StatusCode);
        Assert.False(coordinator.GetSnapshot().Apps[0].IsPaused);

        Assert.Equal(HttpStatusCode.OK, (await http.PostAsync($"/api/apps/{appId}/stop", null)).StatusCode);
        Assert.Equal(AppStatus.Stopped, monitor.GetStatus(appId));

        var pauseGlobal = await http.PostAsJsonAsync("/api/settings/auto-restart-paused", new { paused = true });
        Assert.Equal(HttpStatusCode.OK, pauseGlobal.StatusCode);
        Assert.True(coordinator.GetSnapshot().AutoRestartPaused);

        // 5. File system browse endpoint
        var browseResp = await http.GetAsync($"/api/fs?mode=file&path={Uri.EscapeDataString(_tempDir)}");
        Assert.Equal(HttpStatusCode.OK, browseResp.StatusCode);
        var browseJson = await browseResp.Content.ReadAsStringAsync();
        Assert.Contains("worker.bat", browseJson);

        // 6. History endpoints
        var histResp = await http.GetAsync($"/api/apps/{appId}/history");
        Assert.Equal(HttpStatusCode.OK, histResp.StatusCode);
        var clearResp = await http.DeleteAsync($"/api/apps/{appId}/history");
        Assert.Equal(HttpStatusCode.OK, clearResp.StatusCode);

        // 7. Live SSE stream receives initial snapshot and updates
        using var sseReq = new HttpRequestMessage(HttpMethod.Get, "/api/events");
        using var sseResp = await http.SendAsync(sseReq, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, sseResp.StatusCode);
        Assert.Equal("text/event-stream", sseResp.Content.Headers.ContentType?.MediaType);

        await using var sseStream = await sseResp.Content.ReadAsStreamAsync();
        using var reader = new StreamReader(sseStream);
        var firstEventLine = await reader.ReadLineAsync();
        var firstDataLine = await reader.ReadLineAsync();
        Assert.Equal("event: state", firstEventLine);
        Assert.NotNull(firstDataLine);
        Assert.Contains("Worker Renamed", firstDataLine);

        // 8. Remove app via API
        var delResp = await http.DeleteAsync($"/api/apps/{appId}");
        Assert.Equal(HttpStatusCode.OK, delResp.StatusCode);
        Assert.Empty(coordinator.GetSnapshot().Apps);
    }

    [Fact]
    public async Task WebUi_BlocksDnsRebindingCrossSiteCsrfAndPublicBindIps()
    {
        var (coordinator, webUi, _) = CreateStack();
        using var _c = coordinator;
        using var _w = webUi;

        await coordinator.InitializeAsync();

        // Attempting to bind ONLY a public IP must refuse to start.
        var port = GetFreeLoopbackPort();
        await webUi.ReconfigureAsync(enabled: true, port, ["8.8.8.8"]);
        Assert.False(webUi.IsRunning);
        Assert.NotNull(webUi.LastError);

        // Start cleanly on loopback and verify Host + Origin protections.
        await webUi.ReconfigureAsync(enabled: true, port, ["127.0.0.1"]);
        Assert.True(webUi.IsRunning);

        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };

        // DNS rebinding Host header -> 403
        using var rebindReq = new HttpRequestMessage(HttpMethod.Get, "/api/state");
        rebindReq.Headers.Host = $"evil.example.com:{port}";
        var rebindResp = await http.SendAsync(rebindReq);
        Assert.Equal(HttpStatusCode.Forbidden, rebindResp.StatusCode);

        // Cross-site POST Origin -> 403
        using var csrfReq = new HttpRequestMessage(HttpMethod.Post, "/api/apps/stop-all");
        csrfReq.Headers.Add("Origin", "https://evil.example.com");
        csrfReq.Headers.Add("Sec-Fetch-Site", "cross-site");
        var csrfResp = await http.SendAsync(csrfReq);
        Assert.Equal(HttpStatusCode.Forbidden, csrfResp.StatusCode);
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

        public Task InitializeAsync(IEnumerable<ManagedAppConfig> apps, CancellationToken ct = default)
        {
            foreach (var app in apps)
            {
                _statuses[app.Id] = app.IsPaused ? AppStatus.Paused : AppStatus.Stopped;
            }
            return Task.CompletedTask;
        }

        public Task UpdateAppAsync(ManagedAppConfig app, CancellationToken ct = default)
        {
            _statuses.TryAdd(app.Id, app.IsPaused ? AppStatus.Paused : AppStatus.Stopped);
            return Task.CompletedTask;
        }

        public Task RemoveAppAsync(Guid appId, CancellationToken ct = default)
        {
            _statuses.Remove(appId);
            return Task.CompletedTask;
        }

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
