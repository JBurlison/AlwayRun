using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AlwaysRun.Infrastructure;
using AlwaysRun.Models;
using Microsoft.Extensions.Logging;

namespace AlwaysRun.Services;

/// <summary>
/// JSON-based configuration service with atomic writes.
/// </summary>
public sealed class ConfigService : IConfigService, IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    private readonly ILogger<ConfigService> _logger;
    private readonly string _configFilePath;
    private readonly SemaphoreSlim _lock = new(1, 1);

    public ConfigService(ILogger<ConfigService> logger)
        : this(logger, AppPaths.ConfigFilePath)
    {
    }

    internal ConfigService(ILogger<ConfigService> logger, string configFilePath)
    {
        _logger = logger;
        _configFilePath = configFilePath;
    }

    /// <inheritdoc/>
    public async ValueTask<AppConfiguration> LoadAsync(CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        var filePath = _configFilePath;
        try
        {
            if (!File.Exists(filePath))
            {
                _logger.LogInformation("Configuration file not found at {FilePath}, creating default configuration", filePath);
                var defaultConfig = AppConfiguration.CreateDefault();
                await SaveInternalAsync(defaultConfig, ct);
                return defaultConfig;
            }

            _logger.LogDebug("Loading configuration from {FilePath}", filePath);
            var json = await File.ReadAllTextAsync(filePath, ct);
            var repairedLegacyJson = false;
            AppConfiguration? config;

            try
            {
                config = JsonSerializer.Deserialize<AppConfiguration>(json, JsonOptions);
            }
            catch (JsonException firstException)
            {
                // Some early/hand-edited configuration files contain non-breaking
                // spaces and unnecessary escapes such as \_ or \:. They are not
                // strict JSON, but their intent is unambiguous, so repair and retry.
                var repairedJson = RepairLegacyJson(json);
                if (string.Equals(repairedJson, json, StringComparison.Ordinal))
                {
                    throw;
                }

                _logger.LogWarning(firstException,
                    "Configuration uses legacy non-standard JSON escaping; repairing it");
                config = JsonSerializer.Deserialize<AppConfiguration>(repairedJson, JsonOptions);
                repairedLegacyJson = true;
            }

            if (config is null)
            {
                _logger.LogWarning("Configuration file was empty or invalid, returning default configuration");
                PreserveUnreadableConfig(filePath);
                return AppConfiguration.CreateDefault();
            }

            var needsMigration = config.SchemaVersion < AppConfiguration.CurrentSchemaVersion || repairedLegacyJson;
            config = NormalizeAndMigrateConfiguration(config, out var wasNormalized);

            if (needsMigration || wasNormalized)
            {
                _logger.LogInformation(
                    "Migrating/normalizing configuration (schema {OldVersion} -> {NewVersion})",
                    config.SchemaVersion, AppConfiguration.CurrentSchemaVersion);
                try
                {
                    await SaveInternalAsync(config, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // A migration write is desirable, but inability to replace an
                    // older protected/locked file must not prevent monitoring.
                    _logger.LogWarning(ex,
                        "Configuration was migrated in memory but could not be rewritten; continuing with {AppCount} apps",
                        config.Apps.Count);
                }
            }

            _logger.LogInformation("Loaded configuration with {AppCount} managed applications", config.Apps.Count);
            return config;
        }
        catch (JsonException ex)
        {
            _logger.LogError(ex, "Failed to parse configuration file, returning default configuration");
            PreserveUnreadableConfig(filePath);
            return AppConfiguration.CreateDefault();
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// Copies an unreadable config aside before defaults are used. The next save
    /// overwrites config.json, which would otherwise lose every configured app
    /// because of one hand-editing mistake.
    /// </summary>
    private void PreserveUnreadableConfig(string filePath)
    {
        try
        {
            var backupPath = $"{filePath}.unreadable-{DateTime.Now:yyyyMMdd-HHmmss}";
            File.Copy(filePath, backupPath, overwrite: true);
            _logger.LogWarning("Saved a copy of the unreadable configuration to {BackupPath}", backupPath);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not back up the unreadable configuration file {FilePath}", filePath);
        }
    }

    /// <inheritdoc/>
    public async ValueTask SaveAsync(AppConfiguration config, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            await SaveInternalAsync(config, ct);
        }
        finally
        {
            _lock.Release();
        }
    }

    private async ValueTask SaveInternalAsync(AppConfiguration config, CancellationToken ct)
    {
        var filePath = _configFilePath;
        var directory = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var tempPath = $"{filePath}.{Guid.NewGuid():N}.tmp";

        _logger.LogDebug("Saving configuration to {FilePath} with {AppCount} apps", filePath, config.Apps.Count);

        try
        {
            // Write and flush to disk before replacing the live config file.
            await using (var stream = new FileStream(
                tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                bufferSize: 4096, useAsync: true))
            {
                await JsonSerializer.SerializeAsync(stream, config, JsonOptions, ct);
                await stream.FlushAsync(ct);
                stream.Flush(flushToDisk: true);
            }

            CommitTemporaryFile(tempPath, filePath);
        }
        finally
        {
            // Do not leave a stale .tmp file after a failed write or replacement.
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Could not remove temporary configuration file {TempPath}", tempPath);
            }
        }

        _logger.LogInformation("Configuration saved successfully with {AppCount} managed applications", config.Apps.Count);
    }

    private void CommitTemporaryFile(string tempPath, string filePath)
    {
        if (!File.Exists(filePath))
        {
            File.Move(tempPath, filePath);
            return;
        }

        try
        {
            // File.Replace is the preferred atomic operation for an existing file
            // and works in cases where Move(overwrite) lacks delete permission.
            File.Replace(tempPath, filePath, destinationBackupFileName: null, ignoreMetadataErrors: true);
            return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            _logger.LogWarning(ex,
                "Atomic configuration replacement failed; checking attributes and retrying");
        }

        // Some copied configuration files retain a read-only attribute. Clear it and
        // retry atomic File.Replace before falling back to an in-place overwrite.
        var attributes = File.GetAttributes(filePath);
        if ((attributes & FileAttributes.ReadOnly) != 0)
        {
            File.SetAttributes(filePath, attributes & ~FileAttributes.ReadOnly);
            try
            {
                File.Replace(tempPath, filePath, destinationBackupFileName: null, ignoreMetadataErrors: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
                _logger.LogWarning(ex,
                    "Atomic replacement still failed after clearing ReadOnly; trying in-place overwrite");
            }
        }

        File.Copy(tempPath, filePath, overwrite: true);
        File.Delete(tempPath);
    }

    private AppConfiguration NormalizeAndMigrateConfiguration(AppConfiguration config, out bool wasNormalized)
    {
        wasNormalized = false;

        var rawApps = config.Apps;
        if (rawApps is null)
        {
            wasNormalized = true;
            rawApps = [];
        }

        var seenIds = new HashSet<Guid>();
        var normalizedApps = new List<ManagedAppConfig>(rawApps.Count);

        foreach (var app in rawApps)
        {
            if (app is null)
            {
                wasNormalized = true;
                continue;
            }

            var updated = app;

            if (updated.Id == Guid.Empty || !seenIds.Add(updated.Id))
            {
                var newId = Guid.NewGuid();
                seenIds.Add(newId);
                _logger.LogWarning(
                    "Application {DisplayName} had an empty or duplicate Id ({OldId}); assigned new Id {NewId}",
                    updated.DisplayName, updated.Id, newId);
                updated = updated with { Id = newId };
                wasNormalized = true;
            }

            var clampedDelay = Math.Clamp(updated.RestartDelaySeconds,
                ManagedAppConfig.MinRestartDelaySeconds, ManagedAppConfig.MaxRestartDelaySeconds);
            if (clampedDelay != updated.RestartDelaySeconds)
            {
                updated = updated with { RestartDelaySeconds = clampedDelay };
                wasNormalized = true;
            }

            var normalizedInterval = updated.ScheduledRestartIntervalHours <= 0
                ? 24
                : Math.Clamp(updated.ScheduledRestartIntervalHours,
                    ManagedAppConfig.MinScheduledRestartIntervalHours,
                    ManagedAppConfig.MaxScheduledRestartIntervalHours);
            if (normalizedInterval != updated.ScheduledRestartIntervalHours)
            {
                updated = updated with { ScheduledRestartIntervalHours = normalizedInterval };
                wasNormalized = true;
            }

            normalizedApps.Add(updated);
        }

        var normalizedPort = config.WebUiPort <= 0
            ? AppConfiguration.DefaultWebUiPort
            : Math.Clamp(config.WebUiPort, AppConfiguration.MinWebUiPort, AppConfiguration.MaxWebUiPort);
        if (normalizedPort != config.WebUiPort)
        {
            wasNormalized = true;
        }

        var rawBindAddresses = config.WebUiBindAddresses;
        List<string> normalizedBindAddresses;
        if (rawBindAddresses is null)
        {
            wasNormalized = true;
            normalizedBindAddresses = [];
        }
        else
        {
            normalizedBindAddresses = [];
            var seenAddresses = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var raw in rawBindAddresses)
            {
                if (InternalNetworkGuard.TryParseAllowedBindIp(raw, out var ip) && ip is not null)
                {
                    var canonical = ip.ToString();
                    if (seenAddresses.Add(canonical))
                    {
                        normalizedBindAddresses.Add(canonical);
                    }
                    else
                    {
                        wasNormalized = true;
                    }
                    if (!string.Equals(raw, canonical, StringComparison.Ordinal))
                    {
                        wasNormalized = true;
                    }
                }
                else
                {
                    _logger.LogWarning(
                        "Removed non-internal or invalid WebUiBindAddresses entry '{Address}' from configuration",
                        raw);
                    wasNormalized = true;
                }
            }
        }

        return config with
        {
            SchemaVersion = Math.Max(config.SchemaVersion, AppConfiguration.CurrentSchemaVersion),
            Apps = normalizedApps,
            WebUiPort = normalizedPort,
            WebUiBindAddresses = normalizedBindAddresses
        };
    }

    /// <summary>
    /// Repairs JSON produced or edited with legacy escaping rules. Only invalid
    /// backslash escapes inside strings are changed; valid JSON escapes and comments
    /// remain intact. Non-breaking spaces outside strings become regular spaces.
    /// </summary>
    internal static string RepairLegacyJson(string json)
    {
        var repaired = new StringBuilder(json.Length);
        var insideString = false;

        for (var i = 0; i < json.Length; i++)
        {
            var current = json[i];

            if (!insideString)
            {
                // Preserve // line comments verbatim so quotes inside comments do not
                // toggle string state.
                if (current == '/' && i + 1 < json.Length && json[i + 1] == '/')
                {
                    repaired.Append("//");
                    i += 2;
                    while (i < json.Length && json[i] is not ('\r' or '\n'))
                    {
                        repaired.Append(json[i]);
                        i++;
                    }
                    if (i < json.Length)
                    {
                        repaired.Append(json[i]);
                    }
                    continue;
                }

                // Preserve /* ... */ block comments verbatim.
                if (current == '/' && i + 1 < json.Length && json[i + 1] == '*')
                {
                    repaired.Append("/*");
                    i += 2;
                    while (i < json.Length)
                    {
                        if (json[i] == '*' && i + 1 < json.Length && json[i + 1] == '/')
                        {
                            repaired.Append("*/");
                            i++;
                            break;
                        }
                        repaired.Append(json[i]);
                        i++;
                    }
                    continue;
                }

                if (current == '\u00A0')
                {
                    repaired.Append(' ');
                }
                else
                {
                    repaired.Append(current);
                    if (current == '"')
                    {
                        insideString = true;
                    }
                }
                continue;
            }

            if (current == '"')
            {
                repaired.Append(current);
                insideString = false;
                continue;
            }

            if (current != '\\' || i + 1 >= json.Length)
            {
                repaired.Append(current);
                continue;
            }

            var escaped = json[i + 1];
            if (escaped is '"' or '\\' or '/' or 'b' or 'f' or 'n' or 'r' or 't' or 'u')
            {
                repaired.Append(current);
                repaired.Append(escaped);
                i++;
                continue;
            }

            // Drop only the invalid escape marker. The following character is
            // retained on the next iteration (for example, \_ becomes _).
        }

        return repaired.ToString();
    }

    public void Dispose()
    {
        _lock.Dispose();
    }
}
