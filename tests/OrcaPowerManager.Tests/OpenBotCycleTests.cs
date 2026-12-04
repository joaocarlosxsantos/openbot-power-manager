using System;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using OrcaPowerManager.OpenBot;
using Xunit;

namespace OrcaPowerManager.Tests;

public sealed class OpenBotCycleTests
{
    [Fact]
    public void Reader_RecognizesBusyAndFutureRoutineUsingSyntheticDatabase()
    {
        using var database = SyntheticDatabase.Create();
        database.Execute("INSERT INTO projection_deliveries VALUES ('running')");
        database.Execute("INSERT INTO projection_routine_triggers VALUES ('2030-01-01T12:00:00Z', 'routine-1')");
        database.Execute("INSERT INTO projection_agent_routines VALUES ('routine-1', 1)");

        var state = new OpenBotReader(database.Path).Read();

        Assert.Null(state.Error);
        Assert.True(state.Active);
        Assert.Contains("entregas", state.BusySources);
        Assert.Single(state.DueTimes);
        Assert.Equal(DateTimeOffset.Parse("2030-01-01T12:00:00Z").ToUniversalTime(), state.DueTimes[0]);
    }

    [Fact]
    public void Reader_FailsClosedForUnknownActivityState()
    {
        using var database = SyntheticDatabase.Create();
        database.Execute("INSERT INTO projection_deliveries VALUES ('new-future-state')");

        var state = new OpenBotReader(database.Path).Read();

        Assert.True(state.Active);
        Assert.NotNull(state.Error);
        Assert.Empty(state.DueTimes);
    }

    [Fact]
    public void Reader_TreatsPausedFailedAndDoneAsTerminalStates()
    {
        using var database = SyntheticDatabase.Create();
        database.Execute("INSERT INTO projection_channel_tasks VALUES ('{\"state\":\"paused\"}')");
        database.Execute("INSERT INTO projection_channel_tasks VALUES ('{\"state\":\"failed\"}')");
        database.Execute("INSERT INTO projection_channel_tasks VALUES ('{\"state\":\"done\"}')");
        database.Execute("INSERT INTO workflow_runs VALUES ('done')");
        database.Execute("INSERT INTO workflow_runs VALUES ('paused')");

        var state = new OpenBotReader(database.Path).Read();

        Assert.Null(state.Error);
        Assert.False(state.Active);
        Assert.Empty(state.BusySources);
    }

    [Fact]
    public void Reader_FailsClosedWhenDatabaseCannotBeRead()
    {
        var state = new OpenBotReader(Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".db")).Read();

        Assert.True(state.Active);
        Assert.NotNull(state.Error);
    }

    [Fact]
    public void LogFileLockDoesNotCrashAndNextAppendCanRecover()
    {
        string path = Path.Combine(Path.GetTempPath(), $"openbot-log-{Guid.NewGuid():N}.log");
        try
        {
            using (new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                Assert.False(BestEffortLog.TryAppend(path, "blocked synthetic log line"));

            Assert.True(BestEffortLog.TryAppend(path, "recovered synthetic log line"));
            Assert.Contains("recovered synthetic log line", File.ReadAllText(path));
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void WakePlan_ArmsSeveralFutureWakesAndHoldsForDueRoutine()
    {
        var now = DateTimeOffset.Parse("2030-01-01T10:00:00Z");
        var plan = new WakePlan(TimeSpan.FromMinutes(5));
        var future = new OpenBotState(false, null,
            [now.AddHours(1), now.AddHours(2), now.AddMinutes(2)], []);

        var wakes = plan.FutureWakes(future, now);

        Assert.Equal(2, wakes.Length);
        Assert.Equal(now.AddHours(1).AddMinutes(-5), wakes[0]);
        Assert.Equal(now.AddHours(2).AddMinutes(-5), wakes[1]);
        // A due time inside the lead window must already hold power while OpenBot wakes.
        Assert.True(plan.NeedsPower(future, now));

        var gracePlan = new WakePlan(TimeSpan.FromMinutes(5));
        var due = new OpenBotState(false, null, [now], []);
        Assert.True(gracePlan.NeedsPower(due, now));
        Assert.True(gracePlan.NeedsPower(new OpenBotState(false, null, [], []), now.AddMinutes(2)));
        Assert.False(gracePlan.NeedsPower(new OpenBotState(false, null, [], []), now.AddMinutes(5)));
    }

    [Fact]
    public void WakeTasks_AcceptsInstallerTimeRecoveryTriggerAndAddsDueTimeTrigger()
    {
        const string installerXml = """
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.4" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo><Description>OpenBot power manager v1</Description></RegistrationInfo>
              <Triggers><TimeTrigger id="OpenBotRecovery"><Repetition><Interval>PT24H</Interval><Duration>P3650D</Duration><StopAtDurationEnd>false</StopAtDurationEnd></Repetition><StartBoundary>2030-01-01T00:15:00Z</StartBoundary><Enabled>true</Enabled></TimeTrigger></Triggers>
            </Task>
            """;
        var due = new DateTimeOffset(2030, 1, 2, 10, 0, 0, TimeSpan.Zero);

        string? updated = WakeTasks.UpdatedXml(installerXml, [due]);

        Assert.NotNull(updated);
        var document = XDocument.Parse(updated);
        XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
        Assert.NotNull(document.Root!.Element(ns + "Triggers")!.Elements(ns + "TimeTrigger")
            .SingleOrDefault(trigger => (string?)trigger.Attribute("id") == "OpenBotRecovery"));
        Assert.NotNull(document.Root!.Element(ns + "Triggers")!.Elements(ns + "TimeTrigger")
            .SingleOrDefault(trigger => (string?)trigger.Attribute("id") == "OpenBotDue1"));
        Assert.Empty(document.Root!.Element(ns + "Triggers")!.Elements(ns + "CalendarTrigger"));
    }

    private sealed class SyntheticDatabase : IDisposable
    {
        public string Path { get; }
        private readonly Sqlite _database;

        private SyntheticDatabase(string path, Sqlite database)
        {
            Path = path;
            _database = database;
        }

        public static SyntheticDatabase Create()
        {
            string path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"openbot-synthetic-{Guid.NewGuid():N}.db");
            var database = new Sqlite(path, readOnly: false);
            database.Execute("CREATE TABLE projection_deliveries(status TEXT)");
            database.Execute("CREATE TABLE projection_turns(status TEXT, completed_at TEXT)");
            database.Execute("CREATE TABLE projection_channel_tasks(task_json TEXT)");
            database.Execute("CREATE TABLE workflow_runs(status TEXT)");
            database.Execute("CREATE TABLE routine_result_deliveries(status TEXT)");
            database.Execute("CREATE TABLE projection_queue_state(paused INTEGER)");
            database.Execute("CREATE TABLE projection_routine_triggers(next_run_at TEXT, routine_id TEXT)");
            database.Execute("CREATE TABLE projection_agent_routines(routine_id TEXT, active INTEGER)");
            database.Execute("CREATE TABLE projection_channel_routine_triggers(next_run_at TEXT, routine_id TEXT)");
            database.Execute("CREATE TABLE projection_channel_routines(routine_id TEXT, active INTEGER)");
            database.Execute("CREATE TABLE workflow_triggers(next_due_at TEXT, workflow_id TEXT, kind TEXT)");
            database.Execute("CREATE TABLE workflows(workflow_id TEXT, paused INTEGER)");
            return new SyntheticDatabase(path, database);
        }

        public void Execute(string sql) => _database.Execute(sql);

        public void Dispose()
        {
            _database.Dispose();
            File.Delete(Path);
        }
    }
}
