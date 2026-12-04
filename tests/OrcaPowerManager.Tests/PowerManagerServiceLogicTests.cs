using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using OrcaPowerManager.Models;
using OrcaPowerManager.Services;
using Xunit;

namespace OrcaPowerManager.Tests;

public class FakeOrcaCliClient : IOrcaCliClient
{
    public List<AutomationItem> AutomationsToReturn { get; set; } = new();
    public List<AutomationRunItem> RecentRunsToReturn { get; set; } = new();
    public List<AgentItem> AgentsToReturn { get; set; } = new();
    public List<WorkerItem> WorkersToReturn { get; set; } = new();
    public List<string> TriggeredAutomationIds { get; } = new();
    public bool EnsureOpenCalled { get; private set; }

    public Task<List<AutomationItem>> GetAutomationsAsync() => Task.FromResult(AutomationsToReturn);
    public Task<List<AutomationRunItem>> GetRecentRunsAsync(int limit = 5) => Task.FromResult(RecentRunsToReturn);
    public Task<List<AgentItem>> GetAgentsAsync() => Task.FromResult(AgentsToReturn);
    public Task<List<WorkerItem>> GetWorkersAsync() => Task.FromResult(WorkersToReturn);
    public Task<bool> EnsureOrcaOpenAsync()
    {
        EnsureOpenCalled = true;
        return Task.FromResult(true);
    }
    public Task<bool> RunAutomationAsync(string automationId)
    {
        TriggeredAutomationIds.Add(automationId);
        return Task.FromResult(true);
    }
    public Task<bool> HasActiveAgentsOrWorkersAsync()
    {
        bool hasWorking = AgentsToReturn.Exists(a => string.Equals(a.State, "working", StringComparison.OrdinalIgnoreCase));
        bool hasLiveWorker = WorkersToReturn.Exists(w => string.Equals(w.Liveness, "alive", StringComparison.OrdinalIgnoreCase));
        return Task.FromResult(hasWorking || hasLiveWorker);
    }
}

public class FakeTaskSchedulerService : ITaskSchedulerService
{
    public DateTimeOffset? LastScheduledWakeTime { get; private set; }
    public bool TaskExists { get; set; }

    public Task<bool> ScheduleWakeTaskAsync(DateTimeOffset wakeTime, string taskName = "OrcaPowerManagerWake")
    {
        LastScheduledWakeTime = wakeTime;
        TaskExists = true;
        return Task.FromResult(true);
    }

    public Task<bool> RemoveWakeTaskAsync(string taskName = "OrcaPowerManagerWake")
    {
        TaskExists = false;
        return Task.FromResult(true);
    }

    public Task<bool> HasWakeTaskAsync(string taskName = "OrcaPowerManagerWake")
    {
        return Task.FromResult(TaskExists);
    }
}

public class FakeUserActivityMonitor : IUserActivityMonitor
{
    public TimeSpan IdleDurationToReturn { get; set; } = TimeSpan.FromMinutes(10);
    public bool IsGameRunning { get; set; } = false;

    public TimeSpan GetIdleDuration() => IdleDurationToReturn;
    public bool IsUserIdle(TimeSpan threshold) => IdleDurationToReturn >= threshold;
    public bool IsGameOrProtectedProcessRunning() => IsGameRunning;
}

public class PowerManagerServiceLogicTests
{
    [Fact]
    public async Task Should_Identify_Closest_Future_Automation()
    {
        var fakeOrca = new FakeOrcaCliClient();
        var fakeScheduler = new FakeTaskSchedulerService();
        var fakeMonitor = new FakeUserActivityMonitor();

        var future1 = DateTimeOffset.UtcNow.AddHours(2);
        var future2 = DateTimeOffset.UtcNow.AddMinutes(30);

        fakeOrca.AutomationsToReturn = new List<AutomationItem>
        {
            new() { Id = "1", Name = "Tarde", Enabled = true, NextRunAtEpochMs = future1.ToUnixTimeMilliseconds() },
            new() { Id = "2", Name = "Proxima", Enabled = true, NextRunAtEpochMs = future2.ToUnixTimeMilliseconds() },
            new() { Id = "3", Name = "Desabilitada", Enabled = false, NextRunAtEpochMs = DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeMilliseconds() }
        };

        var service = new PowerManagerService(fakeOrca, fakeScheduler, fakeMonitor);

        var next = await service.GetNextScheduledAutomationAsync();

        Assert.NotNull(next);
        Assert.Equal("2", next.Id);
        Assert.Equal("Proxima", next.Name);
    }

    [Fact]
    public async Task Should_Schedule_Wake_3_Minutes_Before_Automation()
    {
        var fakeOrca = new FakeOrcaCliClient();
        var fakeScheduler = new FakeTaskSchedulerService();
        var fakeMonitor = new FakeUserActivityMonitor();

        var autoTime = DateTimeOffset.UtcNow.AddHours(1);

        fakeOrca.AutomationsToReturn = new List<AutomationItem>
        {
            new() { Id = "1", Name = "Manhã", Enabled = true, NextRunAtEpochMs = autoTime.ToUnixTimeMilliseconds() }
        };

        var service = new PowerManagerService(fakeOrca, fakeScheduler, fakeMonitor);

        bool planned = await service.PlanNextWakeAsync(TimeSpan.FromMinutes(3));

        Assert.True(planned);
        Assert.NotNull(fakeScheduler.LastScheduledWakeTime);

        var expectedWake = autoTime.Subtract(TimeSpan.FromMinutes(3));
        var diff = (fakeScheduler.LastScheduledWakeTime.Value - expectedWake).Duration();
        Assert.True(diff < TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task Should_Abort_Hibernate_When_Game_Is_Running()
    {
        var fakeOrca = new FakeOrcaCliClient();
        var fakeScheduler = new FakeTaskSchedulerService();
        var fakeMonitor = new FakeUserActivityMonitor { IsGameRunning = true };

        var service = new PowerManagerService(fakeOrca, fakeScheduler, fakeMonitor);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        bool hibernated = await service.WaitAndHibernateAsync(TimeSpan.FromMinutes(5), TimeSpan.FromMilliseconds(50), cts.Token);

        Assert.False(hibernated);
    }

    [Fact]
    public async Task RunWakeCycleAsync_Should_Plan_Next_Wake_And_Complete_Without_Hibernating()
    {
        var fakeOrca = new FakeOrcaCliClient();
        var fakeScheduler = new FakeTaskSchedulerService();
        var fakeMonitor = new FakeUserActivityMonitor();

        var futureAutoTime = DateTimeOffset.UtcNow.AddHours(1);
        fakeOrca.AutomationsToReturn = new List<AutomationItem>
        {
            new() { Id = "auto-future", Name = "Tarde", Enabled = true, NextRunAtEpochMs = futureAutoTime.ToUnixTimeMilliseconds() }
        };

        bool hibernateCalled = false;
        var service = new SpyPowerManagerService(fakeOrca, fakeScheduler, fakeMonitor, () => hibernateCalled = true);

        bool result = await service.RunWakeCycleAsync(
            maxWaitWindow: TimeSpan.FromSeconds(2),
            checkInterval: TimeSpan.FromMilliseconds(20),
            cancellationToken: CancellationToken.None);

        Assert.True(result);
        Assert.True(fakeOrca.EnsureOpenCalled);
        Assert.False(hibernateCalled);
        Assert.NotNull(fakeScheduler.LastScheduledWakeTime);

        var expectedWake = futureAutoTime.Subtract(TimeSpan.FromMinutes(3));
        var diff = (fakeScheduler.LastScheduledWakeTime.Value - expectedWake).Duration();
        Assert.True(diff < TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task RunWakeCycleAsync_Should_Trigger_Overdue_Only_After_2_Minutes_And_Without_Recent_Run()
    {
        var fakeOrca = new FakeOrcaCliClient();
        var fakeScheduler = new FakeTaskSchedulerService();
        var fakeMonitor = new FakeUserActivityMonitor();

        var now = DateTimeOffset.UtcNow;
        fakeOrca.AutomationsToReturn = new List<AutomationItem>
        {
            new() { Id = "auto-recent", Name = "Dentro da tolerancia", Enabled = true, NextRunAtEpochMs = now.AddSeconds(-30).ToUnixTimeMilliseconds() },
            new() { Id = "auto-overdue", Name = "Atrasada real", Enabled = true, NextRunAtEpochMs = now.AddMinutes(-3).ToUnixTimeMilliseconds() },
            new() { Id = "auto-already-ran", Name = "Ja rodou", Enabled = true, NextRunAtEpochMs = now.AddMinutes(-5).ToUnixTimeMilliseconds() }
        };
        fakeOrca.RecentRunsToReturn = new List<AutomationRunItem>
        {
            new() { Id = "run-1", AutomationId = "auto-already-ran", Status = "completed" }
        };

        var service = new PowerManagerService(fakeOrca, fakeScheduler, fakeMonitor);

        bool result = await service.RunWakeCycleAsync(
            maxWaitWindow: TimeSpan.FromSeconds(2),
            checkInterval: TimeSpan.FromMilliseconds(20),
            cancellationToken: CancellationToken.None);

        Assert.True(result);
        Assert.Single(fakeOrca.TriggeredAutomationIds);
        Assert.Equal("auto-overdue", fakeOrca.TriggeredAutomationIds[0]);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("auto-1; calc.exe")]
    [InlineData("auto-1 && whoami")]
    [InlineData("auto-1\" --evil")]
    public async Task OrcaCliClient_RunAutomationAsync_Should_Reject_Invalid_AutomationId(string invalidId)
    {
        var client = new OrcaCliClient();
        bool result = await client.RunAutomationAsync(invalidId);
        Assert.False(result);
    }

    private sealed class SpyPowerManagerService : PowerManagerService
    {
        private readonly Action _onHibernate;

        public SpyPowerManagerService(
            IOrcaCliClient orcaClient,
            ITaskSchedulerService schedulerService,
            IUserActivityMonitor activityMonitor,
            Action onHibernate)
            : base(orcaClient, schedulerService, activityMonitor)
        {
            _onHibernate = onHibernate;
        }

        public new void ExecuteHibernate()
        {
            _onHibernate();
        }
    }
}
