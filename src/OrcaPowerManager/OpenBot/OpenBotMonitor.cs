using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace OrcaPowerManager.OpenBot;

internal sealed class OpenBotMonitor(OpenBotReader reader, WakePlan plan)
{
    private readonly ChildActivity _children = new();
    private static readonly string LogDirectory =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OrcaPowerManager");

    public int DryRun()
    {
        var now = DateTimeOffset.UtcNow;
        var state = reader.Read();
        var wakes = plan.FutureWakes(state, now);
        string? childReason = ChildReason(now);
        bool hold = plan.NeedsPower(state, now) || childReason != null;
        Log($"Dry-run somente leitura: {Describe(state, hold, childReason)}");
        Log("Dry-run: despertadores UTC = " +
            (wakes.Length == 0 ? "nenhum da agenda" : string.Join(", ", wakes.Select(FormatTime))));
        return state.Error != null || (childReason != null && childReason.StartsWith("processos:")) ? 2 : 0;
    }

    public async Task Run(CancellationToken cancellationToken)
    {
        using var power = new PowerRequest();
        power.Set(true);
        Log("Monitor iniciado.");
        var wakeHealth = new WakeHealth();
        string? previousMessage = null;
        var previousPoll = DateTimeOffset.UtcNow;
        var resumedUntil = DateTimeOffset.MinValue;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var now = DateTimeOffset.UtcNow;
            if (now - previousPoll > TimeSpan.FromSeconds(45))
                resumedUntil = now + WakePlan.Grace;
            previousPoll = now;

            var state = reader.Read();
            var wakes = plan.FutureWakes(state, now);
            string? childReason = ChildReason(now);
            bool hold = plan.NeedsPower(state, now) || childReason != null || now < resumedUntil;

            if (state.Error == null && wakeHealth.ShouldCheck(wakes, now))
            {
                power.Set(true);
                wakeHealth.Check(wakes, now, WakeTasks.Apply);
            }
            hold |= wakeHealth.Error != null;
            power.Set(hold);

            string message = Describe(state, hold, childReason);
            if (wakeHealth.Error != null)
                message += $"; agendador: {wakeHealth.Error}";
            if (now < resumedUntil)
                message += "; carencia de retomada";
            if (message != previousMessage)
            {
                Log(message);
                previousMessage = message;
            }
            await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
        }
    }

    private string? ChildReason(DateTimeOffset now)
    {
        try
        {
            return _children.HasWork(now) ? "atividade em descendentes" : null;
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
        Console.WriteLine(line);
        Directory.CreateDirectory(LogDirectory);
        File.AppendAllText(Path.Combine(LogDirectory, "openbot-power.log"), line + Environment.NewLine);
    }
}
