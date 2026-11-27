using System.Xml.Linq;
using AlwaysRun.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AlwaysRun.Tests.Services;

public sealed class AutoStartServiceTests
{
    private static readonly XNamespace TaskNs = "http://schemas.microsoft.com/windows/2004/02/mit/task";

    [Fact]
    public void BuildTaskXml_IncludesUserSidHighestPrivilegesAndLongRunningSettings()
    {
        const string exePath = @"C:\Program Files\AlwaysRun\AlwaysRun.exe";
        const string userSid = "S-1-5-21-1234567890-123456789-123456789-1001";

        var xml = AutoStartService.BuildTaskXml(exePath, userSid);
        Assert.StartsWith("<?xml version=\"1.0\" encoding=\"UTF-16\"?>", xml);

        var doc = XDocument.Parse(xml);
        Assert.Equal(userSid, doc.Descendants(TaskNs + "LogonTrigger").Elements(TaskNs + "UserId").Single().Value);
        Assert.Equal(userSid, doc.Descendants(TaskNs + "Principal").Elements(TaskNs + "UserId").Single().Value);
        Assert.Equal("InteractiveToken", doc.Descendants(TaskNs + "Principal").Elements(TaskNs + "LogonType").Single().Value);
        Assert.Equal("HighestAvailable", doc.Descendants(TaskNs + "Principal").Elements(TaskNs + "RunLevel").Single().Value);
        Assert.Equal("PT0S", doc.Descendants(TaskNs + "Settings").Elements(TaskNs + "ExecutionTimeLimit").Single().Value);
        Assert.Equal("4", doc.Descendants(TaskNs + "Settings").Elements(TaskNs + "Priority").Single().Value);
        Assert.Equal("false", doc.Descendants(TaskNs + "Settings").Elements(TaskNs + "DisallowStartIfOnBatteries").Single().Value);
        Assert.Equal("false", doc.Descendants(TaskNs + "Settings").Elements(TaskNs + "StopIfGoingOnBatteries").Single().Value);
        Assert.Equal($"\"{exePath}\"", doc.Descendants(TaskNs + "Exec").Elements(TaskNs + "Command").Single().Value);
        Assert.Equal(@"C:\Program Files\AlwaysRun", doc.Descendants(TaskNs + "Exec").Elements(TaskNs + "WorkingDirectory").Single().Value);
    }

    [Fact]
    public async Task SetEnabledAsync_RegistersInMemoryXmlAndRemovesLegacyRunEntry()
    {
        var scheduler = new FakeTaskSchedulerClient();
        var hasLegacy = true;

        using var service = new AutoStartService(
            NullLogger<AutoStartService>.Instance,
            scheduler,
            () => @"C:\Tools\AlwaysRun.exe",
            () => "S-1-5-21-999-1001",
            () => "AlwaysRun (tester)",
            hasLegacyRunEntry: () => hasLegacy,
            removeLegacyRunEntry: () => hasLegacy = false);

        var result = await service.SetEnabledAsync(true);

        Assert.True(result.IsSuccess);
        Assert.True(scheduler.Tasks.ContainsKey("AlwaysRun (tester)"));
        Assert.Contains("S-1-5-21-999-1001", scheduler.Tasks["AlwaysRun (tester)"]);
        Assert.False(hasLegacy);
        Assert.True(await service.IsEnabledAsync());
    }

    [Fact]
    public async Task SetEnabledAsync_DisableDeletesTaskAndLegacyEntry()
    {
        var scheduler = new FakeTaskSchedulerClient();
        scheduler.Tasks["AlwaysRun (tester)"] = "<Task/>";
        var hasLegacy = true;

        using var service = new AutoStartService(
            NullLogger<AutoStartService>.Instance,
            scheduler,
            () => @"C:\Tools\AlwaysRun.exe",
            () => "S-1-5-21-999-1001",
            () => "AlwaysRun (tester)",
            hasLegacyRunEntry: () => hasLegacy,
            removeLegacyRunEntry: () => hasLegacy = false);

        var result = await service.SetEnabledAsync(false);

        Assert.True(result.IsSuccess);
        Assert.False(scheduler.Tasks.ContainsKey("AlwaysRun (tester)"));
        Assert.False(hasLegacy);
        Assert.False(await service.IsEnabledAsync());
    }

    [Fact]
    public async Task SetEnabledAsync_ReturnsFailureAndPreservesLegacyEntryWhenSchedulerThrows()
    {
        var scheduler = new FakeTaskSchedulerClient { ThrowOnRegister = true };
        var hasLegacy = true;

        using var service = new AutoStartService(
            NullLogger<AutoStartService>.Instance,
            scheduler,
            () => @"C:\Tools\AlwaysRun.exe",
            () => "S-1-5-21-999-1001",
            () => "AlwaysRun (tester)",
            hasLegacyRunEntry: () => hasLegacy,
            removeLegacyRunEntry: () => hasLegacy = false);

        var result = await service.SetEnabledAsync(true);

        Assert.False(result.IsSuccess);
        Assert.True(hasLegacy);
    }

    [Fact]
    public async Task IsEnabledAsync_ReturnsTrueWhenOnlyLegacyEntryExists()
    {
        var scheduler = new FakeTaskSchedulerClient();
        using var service = new AutoStartService(
            NullLogger<AutoStartService>.Instance,
            scheduler,
            () => @"C:\Tools\AlwaysRun.exe",
            () => "S-1-5-21-999-1001",
            () => "AlwaysRun (tester)",
            hasLegacyRunEntry: () => true,
            removeLegacyRunEntry: () => { });

        Assert.True(await service.IsEnabledAsync());
    }

    private sealed class FakeTaskSchedulerClient : ITaskSchedulerClient
    {
        public Dictionary<string, string> Tasks { get; } = new(StringComparer.OrdinalIgnoreCase);
        public bool ThrowOnRegister { get; set; }

        public bool TaskExists(string taskName) => Tasks.ContainsKey(taskName);

        public void RegisterTask(string taskName, string xml)
        {
            if (ThrowOnRegister)
            {
                throw new InvalidOperationException("Simulated Task Scheduler error");
            }

            Tasks[taskName] = xml;
        }

        public void DeleteTask(string taskName) => Tasks.Remove(taskName);
    }
}
