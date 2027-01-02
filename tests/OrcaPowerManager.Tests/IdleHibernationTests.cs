using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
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
        public TimeSpan Lead = TimeSpan.FromMinutes(5);
        public TimeSpan Tick = TimeSpan.FromSeconds(30);
        public bool UserPresent;
        public bool Protected;
        public DisplayState Display = DisplayState.Inactive;
        public string? DisplayDetail;
        public bool Held;
        public bool HibernateResult = true;
        public bool ThrowOnHibernate;
        public bool FailRenew;
        public bool FailWakes;
        public RecoverySchedule? Recovery;
        public OrcaActivity Orca = OrcaActivity.Idle;
        public Action<Sim>? OnQueryOrca;
        public int ProtectedChecks;
        public int PowerHandleCount;
        public List<DateTimeOffset> Hibernations { get; } = new();
        public List<string> Log { get; } = new();
        public List<bool> HeldAtHibernate { get; } = new();
        public List<bool> HeldAtQuery { get; } = new();

        public string DatabasePath => _database.Path;

        public void Routine(string dueTime)
        {
            _database.Execute("DELETE FROM projection_routine_triggers");
            _database.Execute("DELETE FROM projection_agent_routines");
            _database.Execute($"INSERT INTO projection_routine_triggers VALUES('2030-01-01T{dueTime}Z','r')");
            _database.Execute("INSERT INTO projection_agent_routines VALUES('r',1)");
        }

        public void ClearRoutines()
        {
            _database.Execute("DELETE FROM projection_routine_triggers");
            _database.Execute("DELETE FROM projection_agent_routines");
        }

        public void Running(bool running)
        {
            _database.Execute("DELETE FROM workflow_runs");
            if (running) _database.Execute("INSERT INTO workflow_runs VALUES('running')");
        }

        public async Task RunUntil(string end, Action<Sim>? step = null)
        {
            using var cancel = new CancellationTokenSource();
            var monitor = new OpenBotMonitor(new OpenBotReader(_database.Path), new WakePlan(Lead),
                syntheticChildWork: () => false, writeLog: Log.Add);
            string suffix = Guid.NewGuid().ToString("N");
            nint handle = 100;
            var hooks = new IdleHooks(
                _ =>
                {
                    OnQueryOrca?.Invoke(this);
                    if (Orca == OrcaActivity.Working) HeldAtQuery.Add(Held);
                    return Task.FromResult((Orca, Orca == OrcaActivity.Unknown ? "Teste" : null));
                },
                () => UserPresent ? TimeSpan.Zero : Now - LastInput,
                () =>
                {
                    ProtectedChecks++;
                    return Protected;
                },
                () => (Display, Display == DisplayState.Unknown ? DisplayDetail ?? "NTSTATUS 0xC0000001" : null),
                () =>
                {
                    Hibernations.Add(Now);
                    HeldAtHibernate.Add(Held);
                    if (ThrowOnHibernate) throw new Win32Exception(5);
                    return HibernateResult;
                });

            await Assert.ThrowsAsync<OperationCanceledException>(() => monitor.Run(
                cancel.Token,
                () => new MonitorStopSignal(
                    $"Local\\OrcaTestIdleStop_{suffix}", $"Local\\OrcaTestIdleStopped_{suffix}",
                    $"Local\\OrcaTestIdleResume_{suffix}", $"Local\\OrcaTestIdleResumed_{suffix}",
                    $"Local\\OrcaTestIdleComplete_{suffix}", $"Local\\OrcaTestIdleShutdown_{suffix}"),
                () => new PowerRequest(
                    () =>
                    {
                        if (FailRenew && PowerHandleCount > 0)
                            throw new Win32Exception(5);
                        PowerHandleCount++;
                        return new SafeFileHandle(++handle, ownsHandle: false);
                    },
                    (_, _) => Held = true,
                    (_, _) => !(Held = false)),
                () => Now,
                (_, _) =>
                {
                    Now = Now.Add(Tick);
                    step?.Invoke(this);
                    if (Now >= At(end)) cancel.Cancel();
                    return Task.CompletedTask;
                },
                _ =>
                {
                    if (FailWakes) throw new InvalidOperationException();
                },
                hooks,
                () => Recovery));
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
        AssertBetween(sim.Hibernations[0], "10:15:00", "10:16:00");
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

        await sim.RunUntil("11:25:00", s =>
        {
            if (s.Now == At("10:30:00")) { s.Running(true); s.Routine("23:00:00"); }
            if (s.Now == At("10:35:00")) s.Running(false);
            if (s.Now == At("10:50:00")) held = s.Held;
            if (s.Now == At("11:00:00")) s.Orca = OrcaActivity.Idle;
        });

        Assert.True(held);
        Assert.DoesNotContain(false, sim.HeldAtQuery); // sem intervalo sem request durante a consulta
        AssertBetween(Assert.Single(sim.Hibernations), "11:14:00", "11:17:00");
    }

    [Fact]
    public async Task InputDuringRoutine_AfterTimerWake_RequiresFifteenMinutes()
    {
        using var sim = new Sim();
        sim.Routine("11:00:00");
        bool woke = false;

        await sim.RunUntil("11:25:00", s =>
        {
            if (!woke && s.Hibernations.Count == 1) { woke = true; s.Now = At("10:55:10"); }
            if (s.Now == At("11:00:10")) { s.Running(true); s.Routine("23:00:00"); s.LastInput = s.Now; }
            if (s.Now == At("11:02:10")) s.Running(false);
        });

        Assert.Equal(2, sim.Hibernations.Count);
        AssertBetween(sim.Hibernations[1], "11:16:30", "11:18:30");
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
        sim.Routine("10:25:00");

        await sim.RunUntil("10:25:00");

        Assert.Empty(sim.Hibernations);
    }

    [Fact]
    public async Task ResumeWithOldInput_WaitsFifteenMinutesFromResume()
    {
        using var sim = new Sim();
        bool jumped = false;

        await sim.RunUntil("13:25:00", s =>
        {
            if (!jumped) { jumped = true; s.Now = At("13:00:00"); }
        });

        AssertBetween(Assert.Single(sim.Hibernations), "13:15:00", "13:16:00");
    }

    [Theory]
    [InlineData(true)]  // retomada curta demais para o monitor perceber
    [InlineData(false)] // falha da chamada: nada de repetir a cada ciclo
    public async Task AfterHibernateCall_IdleClockRestarts(bool result)
    {
        using var sim = new Sim { HibernateResult = result };

        await sim.RunUntil("10:40:00");

        Assert.Equal(2, sim.Hibernations.Count);
        Assert.True(sim.Hibernations[1] - sim.Hibernations[0] >= TimeSpan.FromMinutes(15));
    }

    [Fact]
    public async Task WakeSchedulingFailure_WithFutureRoutine_DoesNotHibernate()
    {
        using var sim = new Sim { FailWakes = true };
        sim.Routine("23:00:00");

        await sim.RunUntil("12:00:00");

        Assert.Empty(sim.Hibernations);
        // Uma tentativa por minuto, nao uma por ciclo (30 s na simulacao).
        Assert.InRange(sim.Log.FindAll(line => line.StartsWith("Hibernacao adiada")).Count, 1, 110);
    }

    [Fact]
    public async Task WakeSchedulingFailure_WithoutFutureRoutine_StillHibernates()
    {
        using var sim = new Sim { FailWakes = true };

        await sim.RunUntil("10:25:00");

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

    [Fact]
    public async Task ProtectedProcess_WhenArmed_ReleasesPowerAndBlocksHibernation()
    {
        using var sim = new Sim();
        bool heldWhileArmed = false;
        bool heldWithProtected = true;

        await sim.RunUntil("11:30:00", s =>
        {
            if (s.Now == At("10:05:00")) s.Running(true);
            if (s.Now == At("10:06:00")) s.Running(false);
            if (s.Now == At("10:12:00")) heldWhileArmed = s.Held; // _armed = true apos rotina
            if (s.Now == At("10:12:30")) s.Protected = true;
            if (s.Now == At("10:13:30")) heldWithProtected = s.Held;
        });

        Assert.True(heldWhileArmed);
        Assert.False(heldWithProtected);
        Assert.Empty(sim.Hibernations);
        Assert.Contains(sim.Log, line => line.Contains("processo protegido"));
    }

    [Fact]
    public async Task EarlyTimerWake_WithinOneMinute_StillHibernatesAfterFiveMinutes()
    {
        using var sim = new Sim();
        sim.Routine("11:00:00"); // wake = 10:55:00
        bool woke = false;
        bool heldAfterWakeGrace = false;

        await sim.RunUntil("11:12:00", s =>
        {
            if (!woke && s.Hibernations.Count == 1) { woke = true; s.Now = At("10:54:40"); } // 20 s antes do wake
            if (s.Now == At("11:00:10")) { s.Running(true); s.Routine("23:00:00"); }
            if (s.Now == At("11:02:10")) s.Running(false);
            if (s.Now == At("11:06:10")) heldAfterWakeGrace = s.Held;
        });

        Assert.Equal(2, sim.Hibernations.Count);
        AssertBetween(sim.Hibernations[1], "11:06:30", "11:08:00");
        Assert.True(heldAfterWakeGrace);
        Assert.True(sim.HeldAtHibernate[1]);
    }

    [Fact]
    public async Task SpuriousInputDuringResumeStabilization_DoesNotCancelTimerWakeOrArmed()
    {
        using var sim = new Sim { Tick = TimeSpan.FromSeconds(10) };
        sim.Routine("11:00:00"); // wake = 10:55:00
        bool woke = false;
        bool heldAt4m30s = false;

        await sim.RunUntil("11:05:00", s =>
        {
            if (!woke && s.Hibernations.Count == 1)
            {
                woke = true;
                s.Now = At("10:55:15");
                s.LastInput = At("10:55:05"); // evento espurio durante retomada (apos wake, antes de now)
                s.ClearRoutines();
            }
            if (s.Now == At("10:55:35")) s.LastInput = At("10:55:35"); // evento espurio dentro da carencia de 30 s
            if (s.Now == At("10:59:45")) heldAt4m30s = s.Held; // apos 4 min de WakePlan.Grace, _armed ainda segura
        });

        Assert.True(heldAt4m30s);
        Assert.Equal(2, sim.Hibernations.Count);
        AssertBetween(sim.Hibernations[1], "11:00:10", "11:00:45");
    }

    [Fact]
    public async Task RealInputAfterResumeStabilization_ClearsTimerWakeAndRequiresFifteenMinutes()
    {
        using var sim = new Sim { Tick = TimeSpan.FromSeconds(10) };
        sim.Routine("11:00:00"); // wake = 10:55:00
        bool woke = false;
        bool heldAfterRealInput = true;

        await sim.RunUntil("11:15:00", s =>
        {
            if (!woke && s.Hibernations.Count == 1)
            {
                woke = true;
                s.Now = At("10:55:15");
                s.ClearRoutines();
            }
            if (s.Now == At("10:55:55")) s.LastInput = At("10:55:55"); // 40 s apos retomada (> 30 s)
            if (s.Now == At("10:59:35")) heldAfterRealInput = s.Held; // apos WakePlan.Grace, _armed foi desarmado
        });

        Assert.False(heldAfterRealInput);
        Assert.Equal(2, sim.Hibernations.Count);
        AssertBetween(sim.Hibernations[1], "11:10:50", "11:11:30");
    }

    [Fact]
    public async Task OrcaWorking_AfterTimerWake_ClearsTimerWakeAndRequiresFifteenMinutes()
    {
        using var sim = new Sim();
        sim.Routine("11:00:00"); // wake = 10:55:00
        bool woke = false;
        bool heldAfterFiveMinutes = false;

        await sim.RunUntil("11:16:00", s =>
        {
            if (!woke && s.Hibernations.Count == 1)
            {
                woke = true;
                s.Now = At("10:55:10");
                s.ClearRoutines();
            }
            if (s.Now == At("10:55:40")) s.Orca = OrcaActivity.Working;
            if (s.Now == At("10:58:40")) s.Orca = OrcaActivity.Idle; // ultimo Working visto em 10:58:10
            if (s.Now == At("11:04:10")) heldAfterFiveMinutes = s.Held; // _armed permanece ligado
        });

        Assert.True(heldAfterFiveMinutes);
        Assert.Equal(2, sim.Hibernations.Count);
        AssertBetween(sim.Hibernations[1], "11:13:00", "11:14:00");
    }

    [Fact]
    public async Task OrcaUnknown_AfterTimerWake_ThenIdle_StillHibernatesAfterFiveMinutes()
    {
        using var sim = new Sim();
        sim.Routine("11:00:00"); // wake = 10:55:00
        bool woke = false;

        await sim.RunUntil("11:10:00", s =>
        {
            if (!woke && s.Hibernations.Count == 1)
            {
                woke = true;
                s.Now = At("10:55:10");
                s.ClearRoutines();
            }
            if (s.Now == At("10:55:40")) s.Orca = OrcaActivity.Unknown;
            if (s.Now == At("10:57:40")) s.Orca = OrcaActivity.Idle; // ultimo Unknown visto em 10:57:10
        });

        Assert.Equal(2, sim.Hibernations.Count);
        AssertBetween(sim.Hibernations[1], "11:02:00", "11:03:30");
    }

    [Fact]
    public async Task OpenBotRecoveryTrigger_TimerWake_HibernatesAfterFiveMinutes()
    {
        using var sim = new Sim
        {
            Recovery = new RecoverySchedule(At("10:55:00"), TimeSpan.FromHours(24), At("10:55:00").AddDays(3650))
        };
        bool woke = false;

        await sim.RunUntil("11:10:00", s =>
        {
            if (!woke && s.Hibernations.Count == 1) { woke = true; s.Now = At("10:54:45"); } // 15 s antes do OpenBotRecovery
        });

        Assert.Equal(2, sim.Hibernations.Count);
        AssertBetween(sim.Hibernations[1], "10:59:40", "11:00:30");
        Assert.True(sim.HeldAtHibernate[1]);
    }

    [Fact]
    public async Task OpenBotRecoveryTrigger_Disabled_ClearsRecoveryAndRequiresFifteenMinutes()
    {
        using var sim = new Sim
        {
            Recovery = new RecoverySchedule(At("10:55:00"), TimeSpan.FromHours(24), At("10:55:00").AddDays(3650))
        };
        bool woke = false;

        await sim.RunUntil("11:15:00", s =>
        {
            if (s.Now == At("10:10:00")) s.Recovery = null;
            if (!woke && s.Hibernations.Count == 1) { woke = true; s.Now = At("10:54:45"); }
        });

        Assert.Equal(2, sim.Hibernations.Count);
        AssertBetween(sim.Hibernations[1], "11:09:30", "11:10:30");
    }

    [Fact]
    public async Task OpenBotRecoveryTrigger_TransientWakeError_PreservesPreviousRecovery()
    {
        using var sim = new Sim
        {
            Recovery = new RecoverySchedule(At("10:55:00"), TimeSpan.FromHours(24), At("10:55:00").AddDays(3650))
        };
        bool woke = false;

        await sim.RunUntil("11:05:00", s =>
        {
            if (s.Now == At("10:10:00"))
            {
                s.FailWakes = true;
                s.Recovery = null;
            }
            if (!woke && s.Hibernations.Count == 1)
            {
                woke = true;
                s.FailWakes = false;
                s.Now = At("10:54:45");
            }
        });

        Assert.Equal(2, sim.Hibernations.Count);
        AssertBetween(sim.Hibernations[1], "10:59:40", "11:00:30");
    }

    [Fact]
    public async Task ConfirmHibernation_UpdatesWakes_ForRoutineAddedBeforeConfirmation()
    {
        using var sim = new Sim();
        bool injected = false;
        bool woke = false;

        // Na confirmacao logo antes da primeira hibernacao, uma nova rotina surge no banco.
        sim.OnQueryOrca = s =>
        {
            if (!injected && s.Now >= At("10:15:00"))
            {
                injected = true;
                s.Routine("12:00:00"); // wake = 11:55:00
            }
        };

        await sim.RunUntil("12:10:00", s =>
        {
            if (!woke && s.Hibernations.Count == 1)
            {
                woke = true;
                s.Now = At("11:55:10");
                s.ClearRoutines();
            }
        });

        Assert.Equal(2, sim.Hibernations.Count);
        AssertBetween(sim.Hibernations[1], "12:00:00", "12:01:00"); // 5 min (timer wake reconhecido), nao 15 min
    }

    [Fact]
    public async Task TransientDatabaseError_DoesNotOverwritePreviousWakes()
    {
        using var sim = new Sim();
        sim.Routine("11:00:00"); // wake = 10:55:00
        bool woke = false;
        bool brokeDb = false;

        // Forca um erro de leitura SQLite logo antes de saltar para a retomada.
        await sim.RunUntil("11:05:00", s =>
        {
            if (!brokeDb && s.Now == At("10:05:00"))
            {
                brokeDb = true;
                s.Running(false);
                // Estado desconhecido na tabela provoca state.Error != null sem apagar o arquivo.
                using var db = new Sqlite(s.DatabasePath, readOnly: false);
                db.Execute("INSERT INTO projection_deliveries VALUES('erro-transitorio')");
            }
            else if (brokeDb && !woke && s.Now == At("10:06:00"))
            {
                using var db = new Sqlite(s.DatabasePath, readOnly: false);
                db.Execute("DELETE FROM projection_deliveries");
                woke = true;
                s.Now = At("10:55:10");
                s.ClearRoutines();
            }
        });

        AssertBetween(Assert.Single(sim.Hibernations), "11:00:00", "11:01:00");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HibernateFailure_WhenArmed_DoesNotRenew_DisarmsAndReleasesPowerProtection(bool throwOnHibernate)
    {
        using var sim = new Sim
        {
            HibernateResult = false,
            ThrowOnHibernate = throwOnHibernate
        };
        int handlesBeforeFailure = 0;
        int handlesAfterFailure = 0;
        bool heldAfterFailure = true;
        bool heldLater = true;

        await sim.RunUntil("10:30:00", s =>
        {
            if (s.Now == At("10:05:00")) s.Running(true);
            if (s.Now == At("10:06:00")) s.Running(false);
            if (s.Now == At("10:20:00")) handlesBeforeFailure = s.PowerHandleCount;
            if (s.Hibernations.Count == 1 && handlesAfterFailure == 0)
            {
                handlesAfterFailure = s.PowerHandleCount;
                heldAfterFailure = s.Held;
            }
            if (s.Now == At("10:25:00")) heldLater = s.Held;
        });

        Assert.Single(sim.Hibernations);
        Assert.Equal(handlesBeforeFailure, handlesAfterFailure); // Renew NAO foi chamado na falha
        Assert.False(heldAfterFailure); // protecao liberada imediatamente na falha
        Assert.False(heldLater); // _armed desarmado: nao volta a segurar energia depois
        Assert.Contains(sim.Log, line => line.Contains("Falha ao hibernar."));
    }

    [Fact]
    public async Task PowerRenewFailure_AfterSuccessfulHibernate_LogsAndDoesNotCrashMonitor()
    {
        using var sim = new Sim { FailRenew = true };

        await sim.RunUntil("10:25:00");

        Assert.Single(sim.Hibernations);
        Assert.Contains(sim.Log, line => line.Contains("Renovar protecao de energia: Win32 5"));
    }

    [Fact]
    public async Task ArmedStep_DoesNotRepeatProtectedProcessEnumeration_WhenOrcaAlreadyPolled()
    {
        using var sim = new Sim { Tick = TimeSpan.FromSeconds(30) };
        int maxChecksInPolledStep = 0;
        int checksAtHibernateStep = 0;
        int checksBeforeStep = 0;

        await sim.RunUntil("10:25:00", s =>
        {
            var stepTime = s.Now - s.Tick;
            int checksThisStep = s.ProtectedChecks - checksBeforeStep;
            // Nos passos com stepTime.Second == 0, polled == true (intervalo de 1 min do Orca): nunca deve enumerar >1 vez.
            if (stepTime.Second == 0 && checksThisStep > maxChecksInPolledStep)
                maxChecksInPolledStep = checksThisStep;
            if (s.Hibernations.Count == 1 && checksAtHibernateStep == 0)
                checksAtHibernateStep = checksThisStep;
            checksBeforeStep = s.ProtectedChecks;

            if (s.Now == At("10:05:30")) s.Running(true);
            if (s.Now == At("10:06:30")) s.Running(false); // ultimo tick ativo: 10:06:00 -> hiberna em 10:21:00 (polled == true)
        });

        Assert.Equal(At("10:21:00"), Assert.Single(sim.Hibernations));
        Assert.Equal(1, maxChecksInPolledStep);
        Assert.Equal(1, checksAtHibernateStep);
    }

    [Theory]
    [InlineData("working")]
    [InlineData("input")]
    [InlineData("protected")]
    [InlineData("display")]
    public async Task PreHibernationRecheck_AbortsWhenActivityAppearsDuringRecheck(string cause)
    {
        using var sim = new Sim { Tick = TimeSpan.FromSeconds(30) };
        bool ranRecheck = false;
        sim.OnQueryOrca = s =>
        {
            // Poll regular ocorre em 10:15:00; em 10:15:30 polled == false e idle atinge 15 min -> releitura pre-hibernacao.
            if (s.Now == At("10:15:30"))
            {
                ranRecheck = true;
                switch (cause)
                {
                    case "working": s.Orca = OrcaActivity.Working; break;
                    case "input": s.LastInput = s.Now; break;
                    case "protected": s.Protected = true; break;
                    case "display": s.Display = DisplayState.Required; break;
                }
            }
        };

        await sim.RunUntil("10:16:00", s =>
        {
            if (s.Now == At("10:00:30")) s.LastInput = At("10:00:30");
        });

        Assert.True(ranRecheck);
        Assert.Empty(sim.Hibernations);
    }

    [Fact]
    public async Task DisplayRequiredByOtherProcess_WhenArmed_ReleasesPowerAndBlocksHibernation()
    {
        using var sim = new Sim();
        bool heldWhileArmed = false;
        bool heldWithDisplay = true;

        await sim.RunUntil("11:30:00", s =>
        {
            if (s.Now == At("10:05:00")) s.Running(true);
            if (s.Now == At("10:06:00")) s.Running(false);
            if (s.Now == At("10:12:00")) heldWhileArmed = s.Held;
            if (s.Now == At("10:12:30")) s.Display = DisplayState.Required;
            if (s.Now == At("10:13:30")) heldWithDisplay = s.Held;
        });

        Assert.True(heldWhileArmed);
        Assert.False(heldWithDisplay);
        Assert.Empty(sim.Hibernations);
        Assert.Contains(sim.Log, line => line.Contains("tela mantida ligada"));
    }

    [Theory]
    [InlineData("10:20:00", "10:34:00", "10:35:30")] // video/reuniao > 15 min
    [InlineData("10:10:00", "10:24:00", "10:25:30")] // video/reuniao < 15 min
    public async Task DisplayRequiredEnds_IdleCountsFromEndOfDisplayRequest(
        string displayEndsAt, string expectedMin, string expectedMax)
    {
        using var sim = new Sim
        {
            LastInput = At("10:00:00"),
            Display = DisplayState.Required
        };

        await sim.RunUntil("10:38:00", s =>
        {
            if (s.Now == At(displayEndsAt)) s.Display = DisplayState.Inactive;
        });

        AssertBetween(Assert.Single(sim.Hibernations), expectedMin, expectedMax);
    }

    [Fact]
    public async Task DisplayQueryFailure_BlocksHibernationAndLogs()
    {
        using var sim = new Sim { Display = DisplayState.Unknown, DisplayDetail = "NTSTATUS 0xC000000D" };

        await sim.RunUntil("11:00:00");

        Assert.Empty(sim.Hibernations);
        Assert.Contains(sim.Log, line => line.Contains("NTSTATUS 0xC000000D"));
    }

    [Theory]
    [InlineData(true, 0u, 0, "Inactive")]
    [InlineData(true, 0x00000001u, 0, "Inactive")] // ES_SYSTEM_REQUIRED nao bloqueia
    [InlineData(true, 0x00000002u, 0, "Required")] // ES_DISPLAY_REQUIRED bloqueia
    [InlineData(true, 0x00000003u, 0, "Required")] // SYSTEM + DISPLAY bloqueia
    [InlineData(false, 0u, unchecked((int)0xC000000D), "Unknown")]
    public void CheckDisplayRequired_BlocksOnlyOnDisplayRequiredAndFailsSafe(
        bool ok, uint flags, int status, string expected)
    {
        var (state, detail) = IdleHooks.CheckDisplayRequired(() => (ok, flags, status));

        Assert.Equal(expected, state.ToString());
        if (expected == "Unknown")
            Assert.Equal("NTSTATUS 0xC000000D", detail);
    }

    [Fact]
    public void PowrProf_QuerySystemExecutionState_SucceedsOnWindows()
    {
        var (ok, _, status) = OrcaPowerManager.Interop.PowrProf.QuerySystemExecutionState();

        Assert.True(ok, $"CallNtPowerInformation(SystemExecutionState) returned NTSTATUS 0x{unchecked((uint)status):X8}");
    }

    [Fact]
    public void CheckDisplayRequired_WhenQueryThrows_ReturnsUnknownFailSafe()
    {
        var (state, detail) = IdleHooks.CheckDisplayRequired(() => throw new DllNotFoundException());

        Assert.Equal(DisplayState.Unknown, state);
        Assert.Equal("DllNotFoundException", detail);
    }

    [Fact]
    public void IsProtectedRunning_WhenCheckThrows_ReturnsTrueFailSafe() =>
        Assert.True(IdleHooks.IsProtectedRunning(() => throw new InvalidOperationException()));

    [Fact]
    public async Task LeadMinutesFifteen_DoesNotHibernateInSubSecondGapWithoutWake()
    {
        using var sim = new Sim
        {
            Lead = TimeSpan.FromMinutes(15),
            Now = DateTimeOffset.Parse("2030-01-01T10:00:00.500Z").ToUniversalTime(),
            Tick = TimeSpan.FromSeconds(30)
        };
        sim.Routine("10:30:00.800"); // em 10:15:00.500 (quando idle atinge 15 min), due = now + 15m + 300ms

        await sim.RunUntil("10:16:30");

        Assert.Empty(sim.Hibernations);
    }

    private sealed class TrackingProcess : Process
    {
        public bool IsDisposed { get; private set; }

        protected override void Dispose(bool disposing)
        {
            IsDisposed = true;
            base.Dispose(disposing);
        }
    }

    [Fact]
    public void HasGameProcess_DisposesEveryProcess_IncludingAfterEarlyMatch()
    {
        var first = new TrackingProcess();
        var second = new TrackingProcess();

        bool running = UserActivityMonitor.HasGameProcess(
            [first, second],
            p => ReferenceEquals(p, first) ? "cs2" : "notepad");

        Assert.True(running);
        Assert.True(first.IsDisposed);
        Assert.True(second.IsDisposed);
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
    [InlineData("""{"ok":true,"result":{"app":{"running":false,"restarting":false},"runtime":{"reachable":false}}}""", "", "Idle")]
    [InlineData("""{"ok":true,"result":{"app":{"running":false,"restarting":null},"runtime":{"reachable":false}}}""", "", "Idle")]
    [InlineData("""{"ok":true,"result":{"app":{"running":false,"restarting":true}}}""", "", "Unknown")]
    [InlineData("""{"ok":true,"result":{"app":{"running":false,"restarting":true},"runtime":{"reachable":true}}}""", """{"ok":true,"result":{"agents":[],"truncated":false}}""", "Unknown")]
    [InlineData("""{"ok":true,"result":{"app":{"running":false},"runtime":{"reachable":true}}}""", """{"ok":true,"result":{"agents":[{}],"truncated":false}}""", "Working")]
    [InlineData("""{"ok":true,"result":{"app":{"running":false},"runtime":{"reachable":true}}}""", """{"ok":true,"result":{"agents":[],"truncated":false}}""", "Idle")]
    [InlineData("""{"ok":true,"result":{"app":{"running":false},"runtime":{"reachable":true}}}""", """{"ok":true,"result":{"agents":[],"truncated":true}}""", "Unknown")]
    [InlineData("""{"ok":true,"result":{"app":{"running":true},"runtime":{"reachable":false}}}""", "", "Unknown")]
    [InlineData("""{"ok":false,"error":{"code":"runtime_unavailable"}}""", "", "Unknown")]
    public async Task OrcaProbe_ReadsCliResponses(string status, string agents, string expected)
    {
        var calls = new List<string[]>();
        var probe = new OrcaProbe((args, _) =>
        {
            calls.Add(args);
            return Task.FromResult((0, args[0] == "status" ? status : agents));
        }, () => true);

        var (activity, _) = await probe.QueryAsync(CancellationToken.None);

        Assert.Equal(expected, activity.ToString());
        Assert.Equal(["status", "--environment", "local", "--json"], calls[0]);
        if (calls.Count > 1)
            Assert.Equal(["agent", "list", "--environment", "local", "--state", "working", "--json"], calls[1]);
    }

    [Theory]
    [InlineData(1, 0)]
    [InlineData(0, 2)]
    public async Task OrcaProbe_NonZeroExitCode_ReturnsUnknownBeforeParsing(int statusExit, int listExit)
    {
        var probe = new OrcaProbe((args, _) => Task.FromResult(args[0] == "status"
            ? (statusExit, Running)
            : (listExit, """{"ok":true,"result":{"agents":[],"truncated":false}}""")),
            () => true);

        var (activity, detail) = await probe.QueryAsync(CancellationToken.None);

        Assert.Equal(OrcaActivity.Unknown, activity);
        Assert.Contains("CLI exit", detail);
    }

    [Fact]
    public async Task OrcaProbe_RunProcess_ReturnsNonZeroExitCodeAndFailsClosed()
    {
        string cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        var probe = new OrcaProbe(
            (_, ct) => OrcaProbe.RunProcess(cmd, ["/c", "echo {\"ok\":true} & exit /b 3"], ct),
            () => true);

        var (activity, detail) = await probe.QueryAsync(CancellationToken.None);

        Assert.Equal(OrcaActivity.Unknown, activity);
        Assert.Equal("CLI exit 3", detail);
    }

    [Fact]
    public async Task OrcaProbe_Timeout_CancelsCommandAndReturnsUnknown()
    {
        bool commandCanceled = false;
        var probe = new OrcaProbe(async (_, ct) =>
        {
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return (0, Running);
            }
            catch (OperationCanceledException)
            {
                commandCanceled = true;
                throw;
            }
        }, () => true, timeout: TimeSpan.FromMilliseconds(50));

        var (activity, _) = await probe.QueryAsync(CancellationToken.None);

        Assert.Equal(OrcaActivity.Unknown, activity);
        Assert.True(commandCanceled);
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
