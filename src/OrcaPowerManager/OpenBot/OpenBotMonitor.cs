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

    public Task Run(CancellationToken cancellationToken) =>
        Run(cancellationToken, () => new MonitorStopSignal(), () => new PowerRequest(),
            () => DateTimeOffset.UtcNow, (delay, token) => Task.Delay(delay, token), WakeTasks.Apply);

    internal async Task Run(
        CancellationToken cancellationToken,
        Func<MonitorStopSignal> createStopSignal,
        Func<PowerRequest> createPowerRequest,
        Func<DateTimeOffset> utcNow,
        Func<TimeSpan, CancellationToken, Task> delay,
        Action<DateTimeOffset[]> applyWakes)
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
            }
            hold |= wakeHealth.Error != null;
            power.Set(hold);

            string message = Describe(state, hold, childReason);
            if (plan.GraceStateUnknown)
                message += "; estado da carencia desconhecido (falha segura: OCUPADO)";
            if (wakeHealth.Error != null)
                message += $"; agendador: {wakeHealth.Error}";
            if (now < resumedUntil)
                message += "; carencia de retomada";
            if (message != previousMessage)
            {
                writeLog(message);
                previousMessage = message;
            }
            await delay(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
        }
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
