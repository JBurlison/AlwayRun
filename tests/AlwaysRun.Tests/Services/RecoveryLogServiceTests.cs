using System.IO;
using AlwaysRun.Models;
using AlwaysRun.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AlwaysRun.Tests.Services;

public sealed class RecoveryLogServiceTests : IDisposable
{
    private readonly string _tempDir;

    public RecoveryLogServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"AlwaysRun-HistoryTests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    [Fact]
    public async Task LogAndGetHistory_ReturnsNewestFirstAndSkipsMalformedLines()
    {
        var appId = Guid.NewGuid();
        using var service = new RecoveryLogService(NullLogger<RecoveryLogService>.Instance, _tempDir);

        var t1 = new DateTimeOffset(2026, 1, 1, 10, 0, 0, TimeSpan.Zero);
        var t2 = t1.AddMinutes(1);
        await service.LogEventAsync(appId, new RecoveryEvent { Timestamp = t1, EventType = RecoveryEventType.Started });
        await File.AppendAllTextAsync(Path.Combine(_tempDir, $"{appId}.jsonl"), "corrupt-json-line" + Environment.NewLine);
        await service.LogEventAsync(appId, new RecoveryEvent { Timestamp = t2, EventType = RecoveryEventType.Crashed, ExitCode = 1 });

        var history = await service.GetHistoryAsync(appId);
        Assert.Equal(2, history.Count);
        Assert.Equal(RecoveryEventType.Crashed, history[0].EventType);
        Assert.Equal(1, history[0].ExitCode);
        Assert.Equal(RecoveryEventType.Started, history[1].EventType);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public async Task GetHistoryAsync_NonPositiveMaxEntriesReturnsEmpty(int maxEntries)
    {
        var appId = Guid.NewGuid();
        using var service = new RecoveryLogService(NullLogger<RecoveryLogService>.Instance, _tempDir);
        await service.LogEventAsync(appId, new RecoveryEvent { Timestamp = DateTimeOffset.UtcNow, EventType = RecoveryEventType.Started });

        var history = await service.GetHistoryAsync(appId, maxEntries);
        Assert.Empty(history);
    }

    [Fact]
    public async Task LogEventAsync_TrimsOversizedFileEvenWhenLineCountIsBelowRetainedLimit()
    {
        var appId = Guid.NewGuid();
        // Threshold 2 KB, retained line cap 2000; 10 entries of ~400 bytes each exceed 2 KB
        // while staying far below 2000 lines — verifies the byte-budget trim fix.
        using var service = new RecoveryLogService(
            NullLogger<RecoveryLogService>.Instance,
            _tempDir,
            trimThresholdBytes: 2048,
            retainedEntriesAfterTrim: 2000);

        var bigError = new string('E', 350);
        for (var i = 0; i < 12; i++)
        {
            await service.LogEventAsync(appId, new RecoveryEvent
            {
                Timestamp = DateTimeOffset.UtcNow.AddSeconds(i),
                EventType = RecoveryEventType.RestartFailed,
                AttemptNumber = i,
                Error = $"{i}:{bigError}"
            });
        }

        var filePath = Path.Combine(_tempDir, $"{appId}.jsonl");
        var fileLength = new FileInfo(filePath).Length;
        Assert.True(fileLength <= 2048, $"Expected file to be trimmed below 2048 bytes, actual: {fileLength}");

        var history = await service.GetHistoryAsync(appId);
        Assert.NotEmpty(history);
        Assert.Equal(11, history[0].AttemptNumber);
        Assert.Empty(Directory.GetFiles(_tempDir, "*.tmp"));
    }

    [Fact]
    public async Task ClearHistoryAsync_DeletesLogFile()
    {
        var appId = Guid.NewGuid();
        using var service = new RecoveryLogService(NullLogger<RecoveryLogService>.Instance, _tempDir);
        await service.LogEventAsync(appId, new RecoveryEvent { Timestamp = DateTimeOffset.UtcNow, EventType = RecoveryEventType.Started });

        await service.ClearHistoryAsync(appId);

        Assert.False(File.Exists(Path.Combine(_tempDir, $"{appId}.jsonl")));
        Assert.Empty(await service.GetHistoryAsync(appId));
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
}
