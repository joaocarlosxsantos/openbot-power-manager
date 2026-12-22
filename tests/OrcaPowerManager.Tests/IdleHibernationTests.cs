using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using OrcaPowerManager.OpenBot;
using OrcaPowerManager.Services;
using Xunit;

namespace OrcaPowerManager.Tests;

// Relogio, input, Orca, energia e hibernacao sao falsos: nada aqui suspende o PC.
public sealed class IdleHibernationTests
{
    private static DateTimeOffset At(string time) => DateTimeOffset.Parse($"2030-01-01T{time}Z").ToUniversalTime();

    private sealed class Sim : IDisposable
    {
        private readonly OpenBotCycleTests.SyntheticDatabase _database = OpenBotCycleTests.SyntheticDatabase.Create();
        public DateTimeOffset Now = At("10:00:00");
        public DateTimeOffset LastInput = At("08:00:00");
        public bool UserPresent;
        public bool Protected;
        public bool Held;
        public bool HibernateResult = true;
        public bool FailWakes;
        public OrcaActivity Orca = OrcaActivity.Idle;
        public List<DateTimeOffset> Hibernations { get; } = new();
        public List<string> Log { get; } = new();
        public List<bool> HeldAtHibernate { get; } = new();
        public List<bool> HeldAtQuery { get; } = new();

        public void Routine(string dueTime)
        {
            _database.Execute("DELETE FROM projection_routine_triggers");
            _database.Execute("DELETE FROM projection_agent_routines");
            _database.Execute($"INSERT INTO projection_routine_triggers VALUES('2030-01-01T{dueTime}Z','r')");
            _database.Execute("INSERT INTO projection_agent_routines VALUES('r',1)");
        }

        public void Running(bool running)
        {
            _database.Execute("DELETE FROM workflow_runs");
            if (running) _database.Execute("INSERT INTO workflow_runs VALUES('running')");
        }

        public async Task RunUntil(string end, Action<Sim>? step = null)
        {
            using var cancel = new CancellationTokenSource();
            var monitor = new OpenBotMonitor(new OpenBotReader(_database.Path), new WakePlan(TimeSpan.FromMinutes(5)),
                syntheticChildWork: () => false, writeLog: Log.Add);
            string suffix = Guid.NewGuid().ToString("N");
            nint handle = 100;
            var hooks = new IdleHooks(
                _ =>
                {
                    if (Orca == OrcaActivity.Working) HeldAtQuery.Add(Held);
                    return Task.FromResult((Orca, Orca == OrcaActivity.Unknown ? "Teste" : null));
                },
                () => UserPresent ? TimeSpan.Zero : Now - LastInput,
                () => Protected,
                () =>
                {
                    Hibernations.Add(Now);
                    HeldAtHibernate.Add(Held);
                    return HibernateResult;
                });

            await Assert.ThrowsAsync<OperationCanceledException>(() => monitor.Run(
                cancel.Token,
                () => new MonitorStopSignal(
                    $"Local\\OrcaTestIdleStop_{suffix}", $"Local\\OrcaTestIdleStopped_{suffix}",
                    $"Local\\OrcaTestIdleResume_{suffix}", $"Local\\OrcaTestIdleResumed_{suffix}",
                    $"Local\\OrcaTestIdleComplete_{suffix}", $"Local\\OrcaTestIdleShutdown_{suffix}"),
                () => new PowerRequest(
                    () => new SafeFileHandle(++handle, ownsHandle: false),
                    (_, _) => Held = true,
                    (_, _) => !(Held = false)),
                () => Now,
                (_, _) =>
                {
                    Now = Now.AddSeconds(30);
                    step?.Invoke(this);
                    if (Now >= At(end)) cancel.Cancel();
                    return Task.CompletedTask;
                },
                _ => { if (FailWakes) throw new InvalidOperationException(); },
                hooks));
        }

        public void Dispose() => _database.Dispose();
    }

    private static void AssertBetween(DateTimeOffset value, string from, string to) =>
        Assert.InRange(value, At(from), At(to));

    [Fact]
    public async Task HibernatedPc_WakesByTimer_RunsRoutine_HibernatesAgain()
    {
        using var sim = new Sim();
        sim.Routine("11:00:00");
        bool woke = false;
        bool heldAfterGrace = false;

        await sim.RunUntil("11:12:00", s =>
        {
            if (!woke && s.Hibernations.Count == 1) { woke = true; s.Now = At("10:55:10"); }
            if (s.Now == At("11:00:10")) { s.Running(true); s.Routine("23:00:00"); }
            if (s.Now == At("11:02:10")) s.Running(false);
            // Grace terminou (11:04) e X ainda nao: o request continua para o Windows nao suspender.
            if (s.Now == At("11:06:10")) heldAfterGrace = s.Held;
        });

        Assert.Equal(2, sim.Hibernations.Count);
        AssertBetween(sim.Hibernations[0], "10:30:00", "10:31:00");
        AssertBetween(sim.Hibernations[1], "11:06:30", "11:08:00");
        Assert.True(heldAfterGrace);
        Assert.True(sim.HeldAtHibernate[1]); // despertar por timer: request mantido ate a chamada
    }

    [Fact]
    public async Task UserAtThePc_RoutineRuns_NoHibernation()
    {
        using var sim = new Sim { UserPresent = true };
        sim.Routine("10:30:00");

        await sim.RunUntil("12:00:00", s =>
        {
            if (s.Now == At("10:30:00")) { s.Running(true); s.Routine("23:00:00"); }
            if (s.Now == At("10:35:00")) s.Running(false);
        });

        Assert.Empty(sim.Hibernations);
    }

    [Fact]
    public async Task AgentWorking_KeepsPcAwake_ThroughRoutine_ThenHibernates()
    {
        using var sim = new Sim { Orca = OrcaActivity.Working };
        sim.Routine("10:30:00");
        bool held = false;

        await sim.RunUntil("11:40:00", s =>
        {
            if (s.Now == At("10:30:00")) { s.Running(true); s.Routine("23:00:00"); }
            if (s.Now == At("10:35:00")) s.Running(false);
            if (s.Now == At("10:50:00")) held = s.Held;
            if (s.Now == At("11:00:00")) s.Orca = OrcaActivity.Idle;
        });

        Assert.True(held);
        Assert.DoesNotContain(false, sim.HeldAtQuery); // sem intervalo sem request durante a consulta
        AssertBetween(Assert.Single(sim.Hibernations), "11:29:00", "11:32:00");
    }

    [Fact]
    public async Task InputDuringRoutine_AfterTimerWake_RequiresThirtyMinutes()
    {
        using var sim = new Sim();
        sim.Routine("11:00:00");
        bool woke = false;

        await sim.RunUntil("11:40:00", s =>
        {
            if (!woke && s.Hibernations.Count == 1) { woke = true; s.Now = At("10:55:10"); }
            if (s.Now == At("11:00:10")) { s.Running(true); s.Routine("23:00:00"); s.LastInput = s.Now; }
            if (s.Now == At("11:02:10")) s.Running(false);
        });

        Assert.Equal(2, sim.Hibernations.Count);
        AssertBetween(sim.Hibernations[1], "11:30:00", "11:32:00");
    }

    [Fact]
    public async Task OrcaQueryFailure_NeverHibernates_AndLogs()
    {
        using var sim = new Sim { Orca = OrcaActivity.Unknown };

        await sim.RunUntil("12:00:00");

        Assert.Empty(sim.Hibernations);
        Assert.Contains(sim.Log, line => line.Contains("Orca: consulta falhou"));
    }

    [Fact]
    public async Task RoutineWithinFifteenMinutes_DelaysHibernation()
    {
        using var sim = new Sim();
        sim.Routine("10:40:00");

        await sim.RunUntil("10:40:00");

        Assert.Empty(sim.Hibernations);
    }

    [Fact]
    public async Task ResumeWithOldInput_WaitsThirtyMinutesFromResume()
    {
        using var sim = new Sim();
        bool jumped = false;

        await sim.RunUntil("13:40:00", s =>
        {
            if (!jumped) { jumped = true; s.Now = At("13:00:00"); }
        });

        AssertBetween(Assert.Single(sim.Hibernations), "13:30:00", "13:31:00");
    }

    [Theory]
    [InlineData(true)]  // retomada curta demais para o monitor perceber
    [InlineData(false)] // falha da chamada: nada de repetir a cada ciclo
    public async Task AfterHibernateCall_IdleClockRestarts(bool result)
    {
        using var sim = new Sim { HibernateResult = result };

        await sim.RunUntil("11:20:00");

        Assert.Equal(2, sim.Hibernations.Count);
        Assert.True(sim.Hibernations[1] - sim.Hibernations[0] >= TimeSpan.FromMinutes(30));
    }

    [Fact]
    public async Task WakeSchedulingFailure_WithFutureRoutine_DoesNotHibernate()
    {
        using var sim = new Sim { FailWakes = true };
        sim.Routine("23:00:00");

        await sim.RunUntil("12:00:00");

        Assert.Empty(sim.Hibernations);
        // Uma tentativa por minuto, nao uma por ciclo (30 s na simulacao).
        Assert.InRange(sim.Log.FindAll(line => line.StartsWith("Hibernacao adiada")).Count, 1, 95);
    }

    [Fact]
    public async Task WakeSchedulingFailure_WithoutFutureRoutine_StillHibernates()
    {
        using var sim = new Sim { FailWakes = true };

        await sim.RunUntil("10:40:00");

        Assert.Single(sim.Hibernations);
    }

    [Fact]
    public async Task ProtectedProcess_BlocksHibernation_WithoutHoldingPower()
    {
        using var sim = new Sim { Protected = true };

        await sim.RunUntil("12:00:00");

        Assert.Empty(sim.Hibernations);
        Assert.False(sim.Held);
        Assert.Contains(sim.Log, line => line.Contains("processo protegido"));
    }

    [Theory]
    [InlineData("VALORANT-Win64-Shipping", true)]
    [InlineData("League of Legends", true)]
    [InlineData("cs2", true)]
    [InlineData("dota2", true)]
    [InlineData("FortniteClient-Win64-Shipping", true)]
    [InlineData("RiotClientServices", false)]
    [InlineData("LeagueClient", false)]
    [InlineData("steam", false)]
    public void OnlyGameProcesses_BlockHibernation(string process, bool blocks) =>
        Assert.Equal(blocks, UserActivityMonitor.IsGameProcess(process));

    private const string Running = """{"ok":true,"result":{"app":{"running":true},"runtime":{"reachable":true}}}""";

    [Theory]
    [InlineData(Running, """{"ok":true,"result":{"agents":[{}],"truncated":false}}""", "Working")]
    [InlineData(Running, """{"ok":true,"result":{"agents":[],"truncated":false}}""", "Idle")]
    [InlineData(Running, """{"ok":true,"result":{"agents":[],"truncated":true}}""", "Unknown")]
    [InlineData(Running, """{"ok":false}""", "Unknown")]
    [InlineData(Running, "nao e json", "Unknown")]
    [InlineData(Running, """{"ok":true,"result":{}}""", "Unknown")]
    [InlineData("""{"ok":true,"result":{"app":{"running":false},"runtime":{"reachable":false}}}""", "", "Idle")]
    [InlineData("""{"ok":true,"result":{"app":{"running":false,"restarting":true}}}""", "", "Unknown")]
    [InlineData("""{"ok":true,"result":{"app":{"running":true},"runtime":{"reachable":false}}}""", "", "Unknown")]
    [InlineData("""{"ok":false,"error":{"code":"runtime_unavailable"}}""", "", "Unknown")]
    public async Task OrcaProbe_ReadsCliResponses(string status, string agents, string expected)
    {
        var probe = new OrcaProbe((args, _) => Task.FromResult(args[0] == "status" ? status : agents), () => true);

        var (activity, _) = await probe.QueryAsync(CancellationToken.None);

        Assert.Equal(expected, activity.ToString());
    }

    [Theory]
    [InlineData(true, "Idle")]
    [InlineData(false, "Unknown")]
    public async Task OrcaProbe_MissingCli_IsIdleOnlyWhenNotInstalled(bool notInstalled, string expected)
    {
        var probe = new OrcaProbe((_, _) => throw new FileNotFoundException(), () => false, () => notInstalled);

        var (activity, _) = await probe.QueryAsync(CancellationToken.None);

        Assert.Equal(expected, activity.ToString());
    }
}
