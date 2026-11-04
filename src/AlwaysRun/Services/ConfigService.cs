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
public sealed class ConfigService(ILogger<ConfigService> logger) : IConfigService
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

    private readonly SemaphoreSlim _lock = new(1, 1);

    /// <inheritdoc/>
    public async ValueTask<AppConfiguration> LoadAsync(CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        var filePath = AppPaths.ConfigFilePath;
        try
        {
            if (!File.Exists(filePath))
            {
                logger.LogInformation("Configuration file not found at {FilePath}, creating default configuration", filePath);
                var defaultConfig = AppConfiguration.CreateDefault();
                await SaveInternalAsync(defaultConfig, ct);
                return defaultConfig;
            }

            logger.LogDebug("Loading configuration from {FilePath}", filePath);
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

                logger.LogWarning(firstException,
                    "Configuration uses legacy non-standard JSON escaping; repairing it");
                config = JsonSerializer.Deserialize<AppConfiguration>(repairedJson, JsonOptions);
                repairedLegacyJson = true;
            }

            if (config is null)
            {
                logger.LogWarning("Configuration file was empty or invalid, returning default configuration");
                PreserveUnreadableConfig(filePath);
                return AppConfiguration.CreateDefault();
            }

            // Handle schema migration if needed
            if (config.SchemaVersion < AppConfiguration.CurrentSchemaVersion || repairedLegacyJson)
            {
                logger.LogInformation("Migrating configuration from schema version {OldVersion} to {NewVersion}",
                    config.SchemaVersion, AppConfiguration.CurrentSchemaVersion);
                config = MigrateConfiguration(config);
                try
                {
                    await SaveInternalAsync(config, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // A migration write is desirable, but inability to replace an
                    // older protected/locked file must not prevent monitoring.
                    logger.LogWarning(ex,
                        "Configuration was migrated in memory but could not be rewritten; continuing with {AppCount} apps",
                        config.Apps.Count);
                }
            }

            logger.LogInformation("Loaded configuration with {AppCount} managed applications", config.Apps.Count);
            return config;
        }
        catch (JsonException ex)
        {
            logger.LogError(ex, "Failed to parse configuration file, returning default configuration");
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
            logger.LogWarning("Saved a copy of the unreadable configuration to {BackupPath}", backupPath);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not back up the unreadable configuration file {FilePath}", filePath);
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
        AppPaths.EnsureDirectoriesExist();

        var filePath = AppPaths.ConfigFilePath;
        var tempPath = filePath + ".tmp";

        logger.LogDebug("Saving configuration to {FilePath} with {AppCount} apps", filePath, config.Apps.Count);

        // Write to temp file first
        await using (var stream = File.Create(tempPath))
        {
            await JsonSerializer.SerializeAsync(stream, config, JsonOptions, ct);
        }

        try
        {
            CommitTemporaryFile(tempPath, filePath);
        }
        finally
        {
            // Do not leave a stale .tmp file after a failed replacement.
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Could not remove temporary configuration file {TempPath}", tempPath);
            }
        }

        logger.LogInformation("Configuration saved successfully with {AppCount} managed applications", config.Apps.Count);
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
            logger.LogWarning(ex,
                "Atomic configuration replacement failed; trying an in-place overwrite");
        }

        // Some copied configuration files retain a read-only attribute. Clearing
        // only that attribute and overwriting in place avoids requiring delete ACLs.
        var attributes = File.GetAttributes(filePath);
        if ((attributes & FileAttributes.ReadOnly) != 0)
        {
            File.SetAttributes(filePath, attributes & ~FileAttributes.ReadOnly);
        }

        File.Copy(tempPath, filePath, overwrite: true);
        File.Delete(tempPath);
    }

    private static AppConfiguration MigrateConfiguration(AppConfiguration config)
    {
        var migratedApps = config.Apps.Select(app => app with
        {
            ScheduledRestartIntervalHours = app.ScheduledRestartIntervalHours <= 0
                ? 24
                : app.ScheduledRestartIntervalHours
        }).ToList();

        return config with
        {
            SchemaVersion = AppConfiguration.CurrentSchemaVersion,
            Apps = migratedApps
        };
    }

    /// <summary>
    /// Repairs JSON produced or edited with legacy escaping rules. Only invalid
    /// backslash escapes inside strings are changed; valid JSON escapes remain
    /// byte-for-byte equivalent. Non-breaking spaces outside strings become spaces.
    /// </summary>
    private static string RepairLegacyJson(string json)
    {
        var repaired = new StringBuilder(json.Length);
        var insideString = false;

        for (var i = 0; i < json.Length; i++)
        {
            var current = json[i];

            if (!insideString)
            {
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
}
