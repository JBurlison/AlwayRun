using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AlwaysRun.Infrastructure;
using AlwaysRun.Models;
using Microsoft.Extensions.Logging;

namespace AlwaysRun.Services;

/// <summary>
/// JSON-lines file-based recovery log service. One file per application, stored in
/// %APPDATA%/AlwaysRun/history/{appId}.jsonl — one JSON object per line for fast appends.
/// </summary>
public sealed class RecoveryLogService : IRecoveryLogService, IDisposable
{
    // Once a history file passes this size it is trimmed to the newest entries, so an
    // app that crash-loops for months does not grow its file without bound.
    private const long DefaultTrimThresholdBytes = 1024 * 1024;
    private const int DefaultRetainedEntriesAfterTrim = 2000;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly ILogger<RecoveryLogService> _logger;
    private readonly string _historyDirectory;
    private readonly long _trimThresholdBytes;
    private readonly int _retainedEntriesAfterTrim;

    // Events are logged fire-and-forget from several threads, often in pairs (for
    // example Stopped then Paused). Concurrent opens of the same file fail, so all
    // file access goes through this lock.
    private readonly SemaphoreSlim _fileLock = new(1, 1);

    public RecoveryLogService(ILogger<RecoveryLogService> logger)
        : this(logger, Path.Combine(AppPaths.AppDataDirectory, "history"),
            DefaultTrimThresholdBytes, DefaultRetainedEntriesAfterTrim)
    {
    }

    internal RecoveryLogService(
        ILogger<RecoveryLogService> logger,
        string historyDirectory,
        long trimThresholdBytes = DefaultTrimThresholdBytes,
        int retainedEntriesAfterTrim = DefaultRetainedEntriesAfterTrim)
    {
        _logger = logger;
        _historyDirectory = historyDirectory;
        _trimThresholdBytes = trimThresholdBytes;
        _retainedEntriesAfterTrim = retainedEntriesAfterTrim;
    }

    private string GetLogFilePath(Guid appId) =>
        Path.Combine(_historyDirectory, $"{appId}.jsonl");

    /// <inheritdoc/>
    public async ValueTask LogEventAsync(Guid appId, RecoveryEvent recoveryEvent, CancellationToken ct = default)
    {
        try
        {
            await _fileLock.WaitAsync(ct);
            try
            {
                Directory.CreateDirectory(_historyDirectory);

                var filePath = GetLogFilePath(appId);
                var json = JsonSerializer.Serialize(recoveryEvent, JsonOptions);

                await File.AppendAllTextAsync(filePath, json + Environment.NewLine, ct);
                await TrimIfNeededAsync(filePath, ct);
            }
            finally
            {
                _fileLock.Release();
            }

            _logger.LogDebug("Logged {EventType} event for app {AppId}", recoveryEvent.EventType, appId);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Failed to write recovery event for app {AppId}", appId);
        }
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<RecoveryEvent>> GetHistoryAsync(Guid appId, int maxEntries = 500, CancellationToken ct = default)
    {
        if (maxEntries <= 0)
        {
            return [];
        }

        var filePath = GetLogFilePath(appId);

        try
        {
            string[] lines;
            await _fileLock.WaitAsync(ct);
            try
            {
                if (!File.Exists(filePath))
                {
                    return [];
                }

                lines = await File.ReadAllLinesAsync(filePath, ct);
            }
            finally
            {
                _fileLock.Release();
            }

            var events = new List<RecoveryEvent>(Math.Min(lines.Length, maxEntries));

            // Read all lines, then take the most recent entries
            for (var i = lines.Length - 1; i >= 0 && events.Count < maxEntries; i--)
            {
                var line = lines[i];
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                try
                {
                    var entry = JsonSerializer.Deserialize<RecoveryEvent>(line, JsonOptions);
                    if (entry is not null)
                    {
                        events.Add(entry);
                    }
                }
                catch (JsonException ex)
                {
                    _logger.LogWarning(ex, "Skipping malformed history line for app {AppId}", appId);
                }
            }

            return events;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Failed to read recovery history for app {AppId}", appId);
            return [];
        }
    }

    /// <inheritdoc/>
    public async ValueTask ClearHistoryAsync(Guid appId, CancellationToken ct = default)
    {
        try
        {
            await _fileLock.WaitAsync(ct);
            try
            {
                var filePath = GetLogFilePath(appId);
                if (File.Exists(filePath))
                {
                    File.Delete(filePath);
                    _logger.LogInformation("Cleared recovery history for app {AppId}", appId);
                }
            }
            finally
            {
                _fileLock.Release();
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Failed to clear recovery history for app {AppId}", appId);
        }
    }

    private async Task TrimIfNeededAsync(string filePath, CancellationToken ct)
    {
        if (new FileInfo(filePath).Length <= _trimThresholdBytes)
        {
            return;
        }

        var lines = await File.ReadAllLinesAsync(filePath, ct);
        if (lines.Length <= 1)
        {
            return;
        }

        // Retain the newest lines that fit within BOTH the entry limit and a target byte
        // budget (half the trim threshold) so long lines still shrink the file instead of
        // re-reading the entire file on every subsequent append.
        var targetBytes = Math.Max(1, _trimThresholdBytes / 2);
        var newlineBytes = Encoding.UTF8.GetByteCount(Environment.NewLine);
        var retained = new List<string>(Math.Min(lines.Length, _retainedEntriesAfterTrim));
        long accumulatedBytes = 0;

        for (var i = lines.Length - 1; i >= 0 && retained.Count < _retainedEntriesAfterTrim; i--)
        {
            var lineBytes = Encoding.UTF8.GetByteCount(lines[i]) + newlineBytes;
            if (retained.Count > 0 && accumulatedBytes + lineBytes > targetBytes)
            {
                break;
            }

            retained.Add(lines[i]);
            accumulatedBytes += lineBytes;
        }

        retained.Reverse();

        // Atomic write via temporary file so abrupt process exit cannot truncate history.
        var tempPath = $"{filePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            await File.WriteAllLinesAsync(tempPath, retained, ct);
            try
            {
                File.Replace(tempPath, filePath, destinationBackupFileName: null, ignoreMetadataErrors: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
                File.Copy(tempPath, filePath, overwrite: true);
                File.Delete(tempPath);
            }
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch
            {
                // Best-effort temp cleanup.
            }
        }
    }

    public void Dispose()
    {
        _fileLock.Dispose();
    }
}
