using System.IO;
using AlwaysRun.Models;
using AlwaysRun.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AlwaysRun.Tests.Services;

public sealed class ConfigServiceTests : IDisposable
{
    private readonly string _tempDir;

    public ConfigServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"AlwaysRun-ConfigTests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    [Fact]
    public async Task LoadAsync_CreatesDefaultConfigWhenMissing()
    {
        var path = Path.Combine(_tempDir, "config.json");
        using var service = new ConfigService(NullLogger<ConfigService>.Instance, path);

        var config = await service.LoadAsync();

        Assert.True(File.Exists(path));
        Assert.Equal(AppConfiguration.CurrentSchemaVersion, config.SchemaVersion);
        Assert.Empty(config.Apps);
    }

    [Fact]
    public async Task SaveAndLoadAsync_RoundTripsAllProperties()
    {
        var path = Path.Combine(_tempDir, "config.json");
        using var service = new ConfigService(NullLogger<ConfigService>.Instance, path);

        var app = ManagedAppConfig.Create("MyApp", @"C:\Apps\MyApp.exe", AppType.Exe, @"C:\Apps", "--flag", restartDelaySeconds: 15) with
        {
            ScheduledRestartEnabled = true,
            ScheduledRestartIntervalHours = 12,
            ScheduledRestartMethod = ScheduledRestartMethod.CtrlCThenY
        };

        var toSave = new AppConfiguration
        {
            SchemaVersion = AppConfiguration.CurrentSchemaVersion,
            Apps = [app],
            AutoStartEnabled = false,
            ExitOnClose = true,
            AutoRestartPaused = true
        };

        await service.SaveAsync(toSave);
        var loaded = await service.LoadAsync();

        Assert.False(loaded.AutoStartEnabled);
        Assert.True(loaded.ExitOnClose);
        Assert.True(loaded.AutoRestartPaused);
        Assert.Single(loaded.Apps);
        Assert.Equal(app.Id, loaded.Apps[0].Id);
        Assert.Equal(ScheduledRestartMethod.CtrlCThenY, loaded.Apps[0].ScheduledRestartMethod);
        Assert.Equal(12, loaded.Apps[0].ScheduledRestartIntervalHours);
    }

    [Fact]
    public async Task LoadAsync_HandlesNullAppsAndDuplicateIdsAndOutOfRangeValues()
    {
        var path = Path.Combine(_tempDir, "config.json");
        await File.WriteAllTextAsync(path, """{ "schemaVersion": 2, "apps": null }""");

        using var service = new ConfigService(NullLogger<ConfigService>.Instance, path);
        var loaded = await service.LoadAsync();
        Assert.NotNull(loaded.Apps);
        Assert.Empty(loaded.Apps);

        var dupId = Guid.NewGuid();
        await File.WriteAllTextAsync(path, $$"""
        {
          "schemaVersion": 1,
          "apps": [
            {
              "id": "{{dupId}}",
              "displayName": "First",
              "filePath": "C:\\a.exe",
              "appType": "exe",
              "workingDirectory": "C:\\",
              "restartDelaySeconds": 0,
              "scheduledRestartIntervalHours": -5
            },
            {
              "id": "{{dupId}}",
              "displayName": "Second",
              "filePath": "C:\\b.exe",
              "appType": "exe",
              "workingDirectory": "C:\\",
              "restartDelaySeconds": 999999,
              "scheduledRestartIntervalHours": 5000
            }
          ]
        }
        """);

        var migrated = await service.LoadAsync();
        Assert.Equal(AppConfiguration.CurrentSchemaVersion, migrated.SchemaVersion);
        Assert.Equal(2, migrated.Apps.Count);
        Assert.NotEqual(migrated.Apps[0].Id, migrated.Apps[1].Id);
        Assert.Equal(ManagedAppConfig.MinRestartDelaySeconds, migrated.Apps[0].RestartDelaySeconds);
        Assert.Equal(24, migrated.Apps[0].ScheduledRestartIntervalHours);
        Assert.Equal(ManagedAppConfig.MaxRestartDelaySeconds, migrated.Apps[1].RestartDelaySeconds);
        Assert.Equal(ManagedAppConfig.MaxScheduledRestartIntervalHours, migrated.Apps[1].ScheduledRestartIntervalHours);
    }

    [Fact]
    public async Task LoadAsync_RepairsLegacyEscapesEvenWhenCommentsContainQuotes()
    {
        var path = Path.Combine(_tempDir, "config.json");
        var legacyJson =
            "// Comment with \"quote\" inside\n" +
            "/* Block comment with \"another quote\" */\n" +
            "{\u00A0\"schemaVersion\": 1, \"apps\": [{ \"id\": \"" + Guid.NewGuid() +
            "\", \"displayName\": \"My\\_App\\:1\", \"filePath\": \"C:\\\\app.exe\", \"appType\": \"exe\", \"workingDirectory\": \"C:\\\\\" }] }";
        await File.WriteAllTextAsync(path, legacyJson);

        using var service = new ConfigService(NullLogger<ConfigService>.Instance, path);
        var loaded = await service.LoadAsync();

        Assert.Single(loaded.Apps);
        Assert.Equal("My_App:1", loaded.Apps[0].DisplayName);
    }

    [Fact]
    public async Task LoadAsync_BacksUpUnreadableJsonAndReturnsDefault()
    {
        var path = Path.Combine(_tempDir, "config.json");
        await File.WriteAllTextAsync(path, "{ not valid json");

        using var service = new ConfigService(NullLogger<ConfigService>.Instance, path);
        var loaded = await service.LoadAsync();

        Assert.Empty(loaded.Apps);
        var backups = Directory.GetFiles(_tempDir, "config.json.unreadable-*");
        Assert.Single(backups);
    }

    [Fact]
    public async Task SaveAsync_ReplacesReadOnlyConfigFileWithoutLeavingTempFiles()
    {
        var path = Path.Combine(_tempDir, "config.json");
        using var service = new ConfigService(NullLogger<ConfigService>.Instance, path);

        await service.SaveAsync(AppConfiguration.CreateDefault());
        File.SetAttributes(path, FileAttributes.ReadOnly);

        var updated = AppConfiguration.CreateDefault() with { ExitOnClose = true };
        await service.SaveAsync(updated);

        var loaded = await service.LoadAsync();
        Assert.True(loaded.ExitOnClose);
        Assert.Empty(Directory.GetFiles(_tempDir, "*.tmp"));
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                foreach (var file in Directory.GetFiles(_tempDir))
                {
                    File.SetAttributes(file, FileAttributes.Normal);
                }
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
            // Best-effort cleanup.
        }
    }
}
