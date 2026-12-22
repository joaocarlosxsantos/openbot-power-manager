using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace OrcaPowerManager.OpenBot;

internal sealed class OpenBotMonitor
{
    private readonly OpenBotReader reader;
    private readonly WakePlan plan;
    private readonly Func<bool>? syntheticChildWork;
    private readonly Action<string> writeLog;
    private readonly ChildActivity _children = new();
    private static readonly string LogDirectory =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OrcaPowerManager");

    public OpenBotMonitor(OpenBotReader reader, WakePlan plan, Func<bool>? syntheticChildWork = null,
        Action<string>? writeLog = null)
    {
        this.reader = reader;
        this.plan = plan;
        this.syntheticChildWork = syntheticChildWork;
        this.writeLog = writeLog ?? Log;
    }

    public int DryRun()
    {
        var now = DateTimeOffset.UtcNow;
        var state = reader.Read();
        var wakes = plan.FutureWakes(state, now);
        string? childReason = ChildReason(now);
        bool hold = plan.NeedsPower(state, now) || childReason != null;
        writeLog($"Dry-run somente leitura: {Describe(state, hold, childReason)}" +
            (plan.GraceStateUnknown ? "; estado da carencia desconhecido (falha segura: OCUPADO)" : string.Empty));
        writeLog("Dry-run: despertadores UTC = " +
            (wakes.Length == 0 ? "nenhum da agenda" : string.Join(", ", wakes.Select(FormatTime))));
        return state.Error != null || (childReason != null && childReason.StartsWith("processos:")) ? 2 : 0;
    }

    public Task Run(CancellationToken cancellationToken)
    {
        RecoverySchedule? recovery = null;
        return Run(cancellationToken, () => new MonitorStopSignal(), () => new PowerRequest(),
            () => DateTimeOffset.UtcNow, null, wakes => recovery = WakeTasks.Apply(wakes),
            IdleHooks.Create(), () => recovery);
    }

    internal async Task Run(
        CancellationToken cancellationToken,
        Func<MonitorStopSignal> createStopSignal,
        Func<PowerRequest> createPowerRequest,
        Func<DateTimeOffset> utcNow,
        Func<TimeSpan, CancellationToken, Task>? delay,
        Action<DateTimeOffset[]> applyWakes,
        IdleHooks? idleHooks = null, // null: nunca hiberna
        Func<RecoverySchedule?>? getRecovery = null)
    {
        using var stopSignal = createStopSignal();
        using var power = createPowerRequest();
        power.Set(true);
        writeLog("Monitor iniciado.");
        var wakeHealth = new WakeHealth();
        string? previousMessage = null;
        var previousPoll = utcNow();
        var resumedUntil = DateTimeOffset.MinValue;
        plan.ExtendGrace(previousPoll + WakePlan.Grace);
        var hibernation = idleHooks is null ? null : new IdleHibernation(idleHooks, previousPoll);
        if (hibernation != null && getRecovery?.Invoke() is RecoverySchedule initialRecovery)
            hibernation.Recovery = initialRecovery;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (stopSignal.IsRequested)
            {
                stopSignal.AcknowledgeStopRequest();
                if (stopSignal.WaitForCompleteOrResume())
                {
                    power.Set(false);
                    stopSignal.AcknowledgeShutdownComplete();
                    writeLog("Desinstalacao confirmada; protecao de energia liberada.");
                    return;
                }
                power.Set(true);
                stopSignal.AcknowledgeResume();
                previousMessage = null;
                previousPoll = utcNow();
                continue;
            }
            var now = utcNow();
            if (now - previousPoll > TimeSpan.FromSeconds(45))
            {
                power.Renew();
                resumedUntil = now + WakePlan.Grace;
                plan.ExtendGrace(resumedUntil);
                hibernation?.Resumed(previousPoll, now);
            }
            previousPoll = now;

            var state = reader.Read();
            var wakes = plan.FutureWakes(state, now);
            string? childReason = ChildReason(now);
            bool hold = plan.NeedsPower(state, now) || childReason != null || now < resumedUntil;

            if (state.Error == null && wakeHealth.ShouldCheck(wakes, now))
            {
                power.Set(true);
                wakeHealth.Check(wakes, now, applyWakes);
                if (hibernation != null && wakeHealth.Error == null && getRecovery?.Invoke() is RecoverySchedule recovery)
                    hibernation.Recovery = recovery;
            }
            hold |= wakeHealth.Error != null;
            if (hibernation != null)
            {
                if (state.Error == null)
                    hibernation.Wakes = wakes;
                bool routineActive = state.Active || state.Error != null || childReason != null;
                bool routinePending = plan.NeedsPower(state, now) || now < resumedUntil;
                if (hold) power.Set(true); // sem soltar o request enquanto a regra e avaliada
                hold |= await hibernation.Step(now, routineActive, routinePending, state.DueTimes,
                    () => Task.FromResult(ConfirmHibernation(now, wakeHealth, applyWakes, hibernation, getRecovery)),
                    () => Hibernate(idleHooks!, hibernation, power, utcNow),
                    cancellationToken).ConfigureAwait(false);
            }
            power.Set(hold);

            string message = Describe(state, hold, childReason);
            if (plan.GraceStateUnknown)
                message += "; estado da carencia desconhecido (falha segura: OCUPADO)";
            if (wakeHealth.Error != null)
                message += $"; agendador: {wakeHealth.Error}";
            if (now < resumedUntil)
                message += "; carencia de retomada";
            if (hibernation?.Note != null)
                message += $"; {hibernation.Note}";
            if (message != previousMessage)
            {
                writeLog(message);
                previousMessage = message;
            }
            if (delay != null)
                await delay(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
            else
                await stopSignal.WaitForStopAsync(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
        }
    }

    // Rele a agenda e reagenda os despertadores antes de hibernar; sem rotina futura, a falha nao bloqueia.
    private bool ConfirmHibernation(DateTimeOffset now, WakeHealth wakeHealth, Action<DateTimeOffset[]> applyWakes,
        IdleHibernation hibernation, Func<RecoverySchedule?>? getRecovery)
    {
        var state = reader.Read();
        if (state.Active || state.Error != null || ChildReason(now) != null || plan.NeedsPower(state, now) ||
            IdleHibernation.RoutineSoon(state.DueTimes, now))
            return false;
        var wakes = plan.FutureWakes(state, now);
        wakeHealth.Check(wakes, now, applyWakes);
        if (wakeHealth.Error == null && getRecovery?.Invoke() is RecoverySchedule recovery)
            hibernation.Recovery = recovery;
        if (wakeHealth.Error == null || wakes.Length == 0)
        {
            hibernation.Wakes = wakes;
            return true;
        }
        writeLog($"Hibernacao adiada: falha ao agendar o despertar ({wakeHealth.Error}).");
        return false;
    }

    private (bool Succeeded, bool Renewed) Hibernate(IdleHooks hooks, IdleHibernation hibernation, PowerRequest power,
        Func<DateTimeOffset> utcNow)
    {
        writeLog("Ocioso: hibernando.");
        bool succeeded = false;
        try
        {
            succeeded = hooks.Hibernate();
        }
        catch (Exception error)
        {
            writeLog($"Hibernar: {Program.SafeError(error)}");
        }
        hibernation.Restart(utcNow());
        bool renewed = false;
        if (succeeded)
        {
            try
            {
                power.Renew();
                renewed = true;
            }
            catch (Exception error)
            {
                writeLog($"Renovar protecao de energia: {Program.SafeError(error)}");
            }
        }
        writeLog(succeeded ? "Retorno da chamada de hibernacao." : "Falha ao hibernar.");
        return (succeeded, renewed);
    }

    private string? ChildReason(DateTimeOffset now)
    {
        try
        {
            bool active = syntheticChildWork?.Invoke() ?? _children.HasWork(now);
            return active ? (syntheticChildWork is null ? "atividade em descendentes" : "atividade sintética") : null;
        }
        catch (Exception error)
        {
            return $"processos: {Program.SafeError(error)}";
        }
    }

    private static string Describe(OpenBotState state, bool hold, string? childReason)
    {
        string databaseState = state.Error ?? (state.Active ? string.Join(", ", state.BusySources) : "ocioso");
        return $"{(hold ? "OCUPADO" : "OCIOSO")}; base: {databaseState}; " +
            $"processos: {childReason ?? "sem atividade detectada"}; horarios da agenda: {state.DueTimes.Length}";
    }

    private static string FormatTime(DateTimeOffset date) =>
        date.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    internal static void Log(string message)
    {
        string line = $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}] {message}";
        try
        {
            Console.WriteLine(line);
        }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
        BestEffortLog.TryAppend(Path.Combine(LogDirectory, "openbot-power.log"), line);
    }
}
