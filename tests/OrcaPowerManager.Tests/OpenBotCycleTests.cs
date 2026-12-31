using System;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using OrcaPowerManager;
using OrcaPowerManager.OpenBot;
using Xunit;

namespace OrcaPowerManager.Tests;

public sealed class OpenBotCycleTests
{
    [Theory]
    [InlineData("plan", "--plan")]
    [InlineData("wake-check", "--wake-check")]
    [InlineData("--plan", "--plan")]
    [InlineData("--monitor", "--monitor")]
    [InlineData("--wake", "--wake")]
    public void Cli_NormalizesLegacyPlanAndOpenBotModes(string argument, string expected) =>
        Assert.Equal(expected, Program.NormalizeMode(new[] { argument }));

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
    public void DryRun_UsesSyntheticActivityAndCapturesLogsWithoutHostAccess()
    {
        using var database = SyntheticDatabase.Create();
        var messages = new System.Collections.Generic.List<string>();
        var monitor = new OpenBotMonitor(new OpenBotReader(database.Path),
            new WakePlan(TimeSpan.FromMinutes(5)), syntheticChildWork: () => false, writeLog: messages.Add);

        Assert.Equal(0, monitor.DryRun());
        Assert.Contains(messages, message => message.Contains("OCIOSO", StringComparison.Ordinal));
        Assert.DoesNotContain(messages, message => message.Contains("OCUPADO", StringComparison.Ordinal));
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
    public void WakePlan_RetriesTransientGracePersistenceFailure()
    {
        string blocker = Path.Combine(Path.GetTempPath(), $"wake-grace-blocker-{Guid.NewGuid():N}");
        string path = Path.Combine(blocker, "state.txt");
        try
        {
            File.WriteAllText(blocker, "blocks directory creation");
            var now = DateTimeOffset.Parse("2030-01-01T10:00:00Z");
            var due = new OpenBotState(false, null, [now], []);
            var plan = new WakePlan(TimeSpan.FromMinutes(5), path);
            Assert.True(plan.NeedsPower(due, now));
            Assert.True(plan.GraceStateUnknown);

            File.Delete(blocker);
            Directory.CreateDirectory(blocker);
            Assert.True(plan.NeedsPower(new OpenBotState(false, null, [], []), now.AddSeconds(1)));
            Assert.False(plan.GraceStateUnknown);
            Assert.True(File.Exists(path));
            Assert.False(plan.NeedsPower(new OpenBotState(false, null, [], []), now.AddMinutes(5)));
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
            if (Directory.Exists(blocker)) Directory.Delete(blocker, true);
            if (File.Exists(blocker)) File.Delete(blocker);
        }
    }

    [Fact]
    public void WakePlan_DeduplicatesWakeTimesAfterSecondPrecisionTruncation()
    {
        var now = DateTimeOffset.Parse("2030-01-01T10:00:00Z");
        var state = new OpenBotState(false, null,
            [now.AddHours(1).AddMilliseconds(100), now.AddHours(1).AddMilliseconds(900)], []);

        var wakes = new WakePlan(TimeSpan.FromMinutes(5)).FutureWakes(state, now);

        Assert.Single(wakes);
        Assert.Equal(0, wakes[0].Millisecond);
    }

    [Theory]
    [InlineData(15)]
    [InlineData(20)]
    [InlineData(60)]
    public void WakePlan_ClosesSubSecondGapBetweenNeedsPowerAndFutureWakes(int leadMinutes)
    {
        var now = DateTimeOffset.Parse("2030-01-01T10:00:00.500Z").ToUniversalTime();
        var plan = new WakePlan(TimeSpan.FromMinutes(leadMinutes));
        var dueInGap = now.AddMinutes(leadMinutes).AddMilliseconds(300);
        var state = new OpenBotState(false, null, [dueInGap], []);

        var wakes = plan.FutureWakes(state, now);
        bool needsPower = plan.NeedsPower(state, now);

        Assert.Empty(wakes);
        Assert.True(needsPower);

        var dueAfterGap = now.AddMinutes(leadMinutes).AddMilliseconds(600);
        var nextState = new OpenBotState(false, null, [dueAfterGap], []);
        Assert.Single(new WakePlan(TimeSpan.FromMinutes(leadMinutes)).FutureWakes(nextState, now));
    }

    [Fact]
    public void WakeTasks_ParseRecoverySchedule_SupportsTimeCalendarAndDisabledTriggers()
    {
        const string timeXml = """
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.4" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo><Description>OpenBot power manager v1</Description></RegistrationInfo>
              <Triggers><TimeTrigger id="OpenBotRecovery"><Repetition><Interval>PT24H</Interval><Duration>P3650D</Duration><StopAtDurationEnd>false</StopAtDurationEnd></Repetition><StartBoundary>2030-01-01T00:15:00Z</StartBoundary><Enabled>true</Enabled></TimeTrigger></Triggers>
            </Task>
            """;
        var timeSchedule = WakeTasks.ParseRecoverySchedule(timeXml);
        Assert.NotNull(timeSchedule);
        Assert.Equal(TimeSpan.FromHours(24), timeSchedule!.Interval);
        Assert.True(timeSchedule.Matches(
            DateTimeOffset.Parse("2030-01-01T22:00:00Z"),
            DateTimeOffset.Parse("2030-01-02T00:14:40Z"),
            TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(3)));
        Assert.False(timeSchedule.Matches(
            DateTimeOffset.Parse("2030-01-01T22:00:00Z"),
            DateTimeOffset.Parse("2030-01-02T00:20:00Z"),
            TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(3)));

        const string calendarXml = """
            <Task version="1.4" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo><Description>OpenBot power manager v1</Description></RegistrationInfo>
              <Triggers><CalendarTrigger id="OpenBotRecovery"><StartBoundary>2030-01-01T00:15:00Z</StartBoundary><Enabled>true</Enabled><ScheduleByDay><DaysInterval>2</DaysInterval></ScheduleByDay></CalendarTrigger></Triggers>
            </Task>
            """;
        var calSchedule = WakeTasks.ParseRecoverySchedule(calendarXml);
        Assert.NotNull(calSchedule);
        Assert.Equal(TimeSpan.FromDays(2), calSchedule!.Interval);
        Assert.True(calSchedule.Matches(
            DateTimeOffset.Parse("2030-01-02T22:00:00Z"),
            DateTimeOffset.Parse("2030-01-03T00:15:20Z"),
            TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(3)));

        const string disabledXml = """
            <Task version="1.4" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo><Description>OpenBot power manager v1</Description></RegistrationInfo>
              <Triggers><TimeTrigger id="OpenBotRecovery"><StartBoundary>2030-01-01T00:15:00Z</StartBoundary><Enabled>false</Enabled></TimeTrigger></Triggers>
            </Task>
            """;
        Assert.Null(WakeTasks.ParseRecoverySchedule(disabledXml));
    }

    [Fact]
    public async System.Threading.Tasks.Task Monitor_FiveSecondDelay_WakesImmediatelyOnStopSignal()
    {
        using var database = SyntheticDatabase.Create();
        string suffix = Guid.NewGuid().ToString("N");
        string requestName = $"Local\\OrcaTestFastStop_{suffix}";
        string ackName = $"Local\\OrcaTestFastStopped_{suffix}";
        string resumeName = $"Local\\OrcaTestFastResume_{suffix}";
        string resumedName = $"Local\\OrcaTestFastResumed_{suffix}";
        string completeName = $"Local\\OrcaTestFastComplete_{suffix}";
        string shutdownName = $"Local\\OrcaTestFastShutdown_{suffix}";
        using var complete = new System.Threading.EventWaitHandle(false, System.Threading.EventResetMode.AutoReset, completeName);
        using var shutdownComplete = new System.Threading.EventWaitHandle(false, System.Threading.EventResetMode.ManualReset, shutdownName);

        nint handle = 300;
        using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(10));
        var monitor = new OpenBotMonitor(new OpenBotReader(database.Path), new WakePlan(TimeSpan.FromMinutes(5)),
            syntheticChildWork: () => false, writeLog: _ => { });

        var runTask = monitor.Run(
            cts.Token,
            () => new MonitorStopSignal(requestName, ackName, resumeName, resumedName, completeName, shutdownName),
            () => new PowerRequest(
                () => new Microsoft.Win32.SafeHandles.SafeFileHandle(++handle, ownsHandle: false),
                (_, _) => true,
                (_, _) => true),
            () => DateTimeOffset.UtcNow,
            delay: null,
            applyWakes: _ => { });

        // Espera o monitor entrar no delay de 5 s.
        await System.Threading.Tasks.Task.Delay(150);
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        Assert.True(MonitorStopSignal.RequestStop(requestName, ackName, TimeSpan.FromSeconds(2)));
        stopwatch.Stop();
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(2),
            $"Stop signal waited {stopwatch.Elapsed.TotalMilliseconds:F0} ms instead of waking the 5s delay.");

        complete.Set();
        await runTask;
        Assert.True(shutdownComplete.WaitOne(TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public void WakePlan_PersistsGraceAcrossRestartAndFailsClosedOnCorruptState()
    {
        string path = Path.Combine(Path.GetTempPath(), $"wake-grace-{Guid.NewGuid():N}.txt");
        try
        {
            var now = DateTimeOffset.Parse("2030-01-01T10:00:00Z");
            var due = new OpenBotState(false, null, [now], []);
            var first = new WakePlan(TimeSpan.FromMinutes(5), path);
            Assert.True(first.NeedsPower(due, now));

            var restarted = new WakePlan(TimeSpan.FromMinutes(5), path);
            Assert.True(restarted.NeedsPower(new OpenBotState(false, null, [], []), now.AddMinutes(2)));
            Assert.False(restarted.NeedsPower(new OpenBotState(false, null, [], []), now.AddMinutes(5)));

            File.WriteAllText(path, "invalid timestamp");
            var corrupt = new WakePlan(TimeSpan.FromMinutes(5), path);
            Assert.True(corrupt.NeedsPower(new OpenBotState(false, null, [], []), now.AddDays(1)));
        }
        finally { if (File.Exists(path)) File.Delete(path); }
    }

    [Fact]
    public async System.Threading.Tasks.Task MonitorStopSignal_ReceivesAcknowledgementUsingOnlySyntheticEvents()
    {
        string suffix = Guid.NewGuid().ToString("N");
        string requestName = $"Local\\OrcaTestStop_{suffix}";
        string ackName = $"Local\\OrcaTestStopped_{suffix}";
        string resumeName = $"Local\\OrcaTestResume_{suffix}";
        string resumedName = $"Local\\OrcaTestResumed_{suffix}";
        string completeName = $"Local\\OrcaTestComplete_{suffix}";
        string shutdownName = $"Local\\OrcaTestShutdown_{suffix}";
        using var complete = new System.Threading.EventWaitHandle(false, System.Threading.EventResetMode.AutoReset, completeName);
        using var shutdownComplete = new System.Threading.EventWaitHandle(false, System.Threading.EventResetMode.ManualReset, shutdownName);
        using var monitor = new MonitorStopSignal(requestName, ackName, resumeName, resumedName, completeName, shutdownName);
        var worker = System.Threading.Tasks.Task.Run(() =>
        {
            var deadline = DateTimeOffset.UtcNow.AddSeconds(3);
            while (DateTimeOffset.UtcNow < deadline)
            {
                if (!monitor.IsRequested) { System.Threading.Thread.Sleep(10); continue; }
                monitor.AcknowledgeStopRequest();
                if (!monitor.WaitForCompleteOrResume()) return false;
                monitor.AcknowledgeShutdownComplete();
                return true;
            }
            return false;
        });

        Assert.True(MonitorStopSignal.RequestStop(requestName, ackName, TimeSpan.FromSeconds(3)));
        complete.Set();
        Assert.True(await worker);
        Assert.True(shutdownComplete.WaitOne(TimeSpan.FromSeconds(3)));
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

    [Fact]
    public void WakeTasks_AcceptsLegacyCalendarRecoveryAndKeepsDueTriggerAsTimeTrigger()
    {
        const string legacyXml = """
            <Task version="1.4" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo><Description>OpenBot power manager v1</Description></RegistrationInfo>
              <Triggers><CalendarTrigger id="OpenBotRecovery"><StartBoundary>2030-01-01T00:15:00Z</StartBoundary><Enabled>true</Enabled><ScheduleByDay><DaysInterval>1</DaysInterval></ScheduleByDay></CalendarTrigger></Triggers>
            </Task>
            """;
        var due = new DateTimeOffset(2030, 1, 2, 10, 0, 0, TimeSpan.Zero);
        var updated = XDocument.Parse(WakeTasks.UpdatedXml(legacyXml, [due])!);
        XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
        Assert.NotNull(updated.Root!.Element(ns + "Triggers")!.Element(ns + "CalendarTrigger"));
        Assert.NotNull(updated.Root!.Element(ns + "Triggers")!.Element(ns + "TimeTrigger"));
    }

    [Fact]
    public async System.Threading.Tasks.Task Monitor_RenewsPowerRequestOnResumeWhenAlreadyHeldWithoutClearingOldHandle()
    {
        using var database = SyntheticDatabase.Create();
        var handles = new System.Collections.Generic.List<Microsoft.Win32.SafeHandles.SafeFileHandle>();
        var setCalls = new System.Collections.Generic.List<(nint Handle, bool PreviousClosedDuringSet)>();
        var clearCalls = new System.Collections.Generic.List<nint>();
        nint nextHandleId = 100;

        PowerRequest CreatePowerRequest() => new(
            create: () =>
            {
                var handle = new Microsoft.Win32.SafeHandles.SafeFileHandle(++nextHandleId, ownsHandle: false);
                handles.Add(handle);
                return handle;
            },
            set: (handle, _) =>
            {
                bool previousClosed = handles.Count > 1 && handles[0].IsClosed;
                setCalls.Add((handle.DangerousGetHandle(), previousClosed));
                return true;
            },
            clear: (handle, _) =>
            {
                clearCalls.Add(handle.DangerousGetHandle());
                return true;
            });

        string suffix = Guid.NewGuid().ToString("N");
        MonitorStopSignal CreateStopSignal() => new(
            $"Local\\OrcaTestResumeStop_{suffix}",
            $"Local\\OrcaTestResumeStopped_{suffix}",
            $"Local\\OrcaTestResumeResume_{suffix}",
            $"Local\\OrcaTestResumeResumed_{suffix}",
            $"Local\\OrcaTestResumeComplete_{suffix}",
            $"Local\\OrcaTestResumeShutdown_{suffix}");

        var now = DateTimeOffset.Parse("2030-01-01T10:00:00Z");
        int delays = 0;
        using var cts = new System.Threading.CancellationTokenSource();
        var monitor = new OpenBotMonitor(
            new OpenBotReader(database.Path),
            new WakePlan(TimeSpan.FromMinutes(5)),
            syntheticChildWork: () => false,
            writeLog: _ => { });

        await Assert.ThrowsAsync<OperationCanceledException>(() => monitor.Run(
            cts.Token,
            CreateStopSignal,
            CreatePowerRequest,
            utcNow: () => now,
            delay: (_, token) =>
            {
                delays++;
                if (delays == 1)
                    now = now.AddMinutes(10); // Simula suspensao S3 (> 45 s) enquanto OCUPADO
                else
                    cts.Cancel();
                return System.Threading.Tasks.Task.CompletedTask;
            },
            applyWakes: _ => { }));

        Assert.Equal(2, handles.Count);
        Assert.Equal(2, setCalls.Count);
        Assert.Equal(handles[0].DangerousGetHandle(), setCalls[0].Handle);
        Assert.Equal(handles[1].DangerousGetHandle(), setCalls[1].Handle);
        Assert.False(setCalls[1].PreviousClosedDuringSet);
        Assert.True(handles[0].IsClosed);
        Assert.Empty(clearCalls);
    }

    [Fact]
    public void PowerRequest_RenewClearsNewHandleOnReleaseAndKeepsOldHandleIfSetFails()
    {
        var handles = new System.Collections.Generic.List<Microsoft.Win32.SafeHandles.SafeFileHandle>();
        var cleared = new System.Collections.Generic.List<nint>();
        nint nextId = 200;
        bool failNextSet = false;

        using var request = new PowerRequest(
            create: () =>
            {
                var handle = new Microsoft.Win32.SafeHandles.SafeFileHandle(++nextId, ownsHandle: false);
                handles.Add(handle);
                return handle;
            },
            set: (_, _) => !failNextSet,
            clear: (handle, _) =>
            {
                cleared.Add(handle.DangerousGetHandle());
                return true;
            });

        request.Set(true);
        failNextSet = true;
        Assert.Throws<System.ComponentModel.Win32Exception>(() => request.Renew());
        Assert.False(handles[0].IsClosed);
        Assert.True(handles[1].IsClosed);

        failNextSet = false;
        request.Renew();
        Assert.True(handles[0].IsClosed);
        Assert.False(handles[2].IsClosed);

        request.Set(false);
        Assert.Equal([handles[2].DangerousGetHandle()], cleared);
    }

    [Fact]
    public void Executable_RunsWithoutConsoleAndReturnsZeroForDryRun()
    {
        using var database = SyntheticDatabase.Create();
        string exe = Path.Combine(AppContext.BaseDirectory, "OrcaPowerManager.exe");
        Assert.True(File.Exists(exe), $"Missing executable: {exe}");

        string scriptPath = Path.Combine(Path.GetTempPath(), $"openbot-noconsole-{Guid.NewGuid():N}.vbs");
        try
        {
            string escapedExe = exe.Replace("\"", "\"\"");
            string escapedDb = database.Path.Replace("\"", "\"\"");
            string escapedLogDir = TestLogIsolation.LogDir.Replace("\"", "\"\"");
            File.WriteAllText(scriptPath,
                $"Dim sh: Set sh = CreateObject(\"WScript.Shell\")\r\n" +
                $"WScript.Quit sh.Run(\"\"\"{escapedExe}\"\" --dry-run --db \"\"{escapedDb}\"\" --log-dir \"\"{escapedLogDir}\"\"\", 0, True)\r\n");

            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "wscript.exe",
                Arguments = $"//B //Nologo \"{scriptPath}\"",
                UseShellExecute = false,
                CreateNoWindow = true
            });
            Assert.NotNull(process);
            Assert.True(process!.WaitForExit(15000));
            Assert.Equal(0, process.ExitCode);
        }
        finally
        {
            if (File.Exists(scriptPath)) File.Delete(scriptPath);
        }
    }

    [Fact]
    public void ChildActivity_StopsTrackingOrphanAfterLeavingOpenBotTree()
    {
        var t0 = DateTimeOffset.Parse("2030-01-01T10:00:00Z");
        var tree = new System.Collections.Generic.Dictionary<uint, (uint Parent, string Name)>
        {
            [100] = (1, "OpenBot.exe"),
            [200] = (100, "shell.exe"),
            [300] = (200, "orphan.exe")
        };
        var counters = new System.Collections.Generic.Dictionary<uint, ChildActivity.Counters>
        {
            [100] = new(100, 1, 0, 0, 0),
            [200] = new(200, 1, 0, 0, 0),
            [300] = new(300, 1, 0, 0, 0)
        };
        var activity = new ChildActivity(() => tree, _ => 1, pid => counters.TryGetValue(pid, out var c) ? c : null, ownPid: 999);

        Assert.True(activity.HasWork(t0));

        // Intermediate parent exits; orphan remains alive and active, outside OpenBot's tree.
        tree.Remove(200);
        counters.Remove(200);
        counters[300] = new(300, 999, 100, 100, 0);

        Assert.False(activity.HasWork(t0.AddSeconds(10)));
    }

    [Fact]
    public void ChildActivity_IgnoresReusedParentPidWhenChildPredatesParent()
    {
        var t0 = DateTimeOffset.Parse("2030-01-01T10:00:00Z");
        var tree = new System.Collections.Generic.Dictionary<uint, (uint Parent, string Name)>
        {
            [100] = (1, "OpenBot.exe"),
            [200] = (100, "unrelated.exe"),
            [300] = (200, "unrelated-child.exe")
        };
        var counters = new System.Collections.Generic.Dictionary<uint, ChildActivity.Counters>
        {
            [100] = new(200, 1, 0, 0, 0),
            [200] = new(100, 50, 10, 10, 0), // created before OpenBot.exe (PID 100 was reused)
            [300] = new(150, 50, 10, 10, 0)
        };
        var activity = new ChildActivity(() => tree, _ => 1, pid => counters.TryGetValue(pid, out var c) ? c : null, ownPid: 999);

        Assert.False(activity.HasWork(t0));
    }

    [Fact]
    public void ChildActivity_FailsConservativelyWhenLiveChildTimesCannotBeRead()
    {
        var t0 = DateTimeOffset.Parse("2030-01-01T10:00:00Z");
        var tree = new System.Collections.Generic.Dictionary<uint, (uint Parent, string Name)>
        {
            [100] = (1, "OpenBot.exe"),
            [200] = (100, "locked.exe")
        };
        var counters = new System.Collections.Generic.Dictionary<uint, ChildActivity.Counters>
        {
            [100] = new(100, 1, 0, 0, 0)
        };
        var activity = new ChildActivity(() => tree, _ => 1, pid => counters.TryGetValue(pid, out var c) ? c : null, ownPid: 999);

        var error = Assert.Throws<System.ComponentModel.Win32Exception>(() => activity.HasWork(t0));
        Assert.Equal(5, error.NativeErrorCode);
    }

    [Fact]
    public void ChildActivity_PreservesOwnExclusionOpenBotSkipAndTwoMinuteLease()
    {
        var t0 = DateTimeOffset.Parse("2030-01-01T10:00:00Z");
        var tree = new System.Collections.Generic.Dictionary<uint, (uint Parent, string Name)>
        {
            [100] = (1, "OpenBot.exe"),
            [200] = (100, "worker.exe"),
            [999] = (100, "OrcaPowerManager.exe"),
            [1000] = (999, "probe-child.exe")
        };
        var counters = new System.Collections.Generic.Dictionary<uint, ChildActivity.Counters>
        {
            [100] = new(100, 1, 0, 0, 0),
            [200] = new(200, 10, 0, 0, 0),
            [999] = new(250, 10, 0, 0, 0),
            [1000] = new(260, 10, 0, 0, 0)
        };
        var activity = new ChildActivity(() => tree, _ => 1, pid => counters.TryGetValue(pid, out var c) ? c : null, ownPid: 999);

        Assert.True(activity.HasWork(t0));
        counters[100] = new(100, 999, 999, 999, 0); // OpenBot.exe activity is ignored
        counters[1000] = new(260, 999, 999, 999, 0); // Own descendant is ignored
        Assert.True(activity.HasWork(t0.AddSeconds(119)));
        Assert.False(activity.HasWork(t0.AddMinutes(2)));
    }

    internal sealed class SyntheticDatabase : IDisposable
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
