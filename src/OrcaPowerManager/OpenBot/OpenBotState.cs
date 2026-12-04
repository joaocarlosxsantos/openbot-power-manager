using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace OrcaPowerManager.OpenBot;

internal sealed record OpenBotState(bool Active, string? Error, DateTimeOffset[] DueTimes, string[] BusySources);

internal sealed class OpenBotReader(string path)
{
    private static readonly (string Name, string Query, string[] Busy, string[] Idle)[] Activity =
    [
        ("entregas", "SELECT status FROM projection_deliveries GROUP BY status",
            ["queued", "starting", "running"], ["completed", "failed", "interrupted", "cancelled"]),
        ("turnos", "SELECT status, completed_at IS NULL FROM projection_turns GROUP BY 1, 2",
            ["running"], ["completed", "failed", "interrupted"]),
        ("tarefas de canal", "SELECT json_extract(task_json, '$.state') FROM projection_channel_tasks GROUP BY 1",
            ["queued", "running", "waiting"], ["completed", "cancelled", "paused", "failed", "done", "stopped"]),
        ("workflows", "SELECT status FROM workflow_runs GROUP BY status",
            ["running", "approval", "stopping"], ["succeeded", "done", "failed", "cancelled", "stopped", "paused"]),
        ("resultados de rotina", "SELECT status FROM routine_result_deliveries GROUP BY status",
            ["pending", "sending"], ["sent", "failed", "uncertain", "quiet"]),
        // A paused queue is a setting. Its pending items, if any, are counted in deliveries.
        ("estado da fila", "SELECT paused FROM projection_queue_state GROUP BY paused", [], ["0", "1"])
    ];

    private static readonly (string Name, string Query, string Enabled)[] Schedules =
    [
        ("agenda de agentes", """
            SELECT t.next_run_at, r.active FROM projection_routine_triggers t
            LEFT JOIN projection_agent_routines r ON r.routine_id = t.routine_id
            """, "1"),
        ("agenda de canais", """
            SELECT t.next_run_at, r.active FROM projection_channel_routine_triggers t
            LEFT JOIN projection_channel_routines r ON r.routine_id = t.routine_id
            """, "1"),
        ("agenda de workflows", """
            SELECT t.next_due_at, w.paused FROM workflow_triggers t
            LEFT JOIN workflows w ON w.workflow_id = t.workflow_id WHERE t.kind = 'schedule'
            """, "0")
    ];

    public OpenBotState Read()
    {
        string source = "abertura";
        try
        {
            using var database = new Sqlite(path);
            database.Execute("BEGIN");
            var busy = new List<string>();
            var dueTimes = new SortedSet<DateTimeOffset>();
            foreach (var activity in Activity)
            {
                source = activity.Name;
                bool active = false;
                foreach (var row in database.Query(activity.Query, source == "turnos" ? 2 : 1))
                {
                    bool isBusy = row[0] is string state && activity.Busy.Contains(state);
                    bool isKnown = isBusy || (row[0] is string idle && activity.Idle.Contains(idle));
                    if (!isKnown || (source == "turnos" && row[1] != (isBusy ? "1" : "0")))
                        return Failure(source, "estado desconhecido ou inconsistente");
                    active |= isBusy;
                }
                if (active)
                    busy.Add(source);
            }

            foreach (var schedule in Schedules)
            {
                source = schedule.Name;
                foreach (var row in database.Query(schedule.Query, 2))
                {
                    if (row[1] is not ("0" or "1"))
                        return Failure(source, "ativacao desconhecida");
                    if (row[1] != schedule.Enabled || row[0] is null)
                        continue;
                    if (!DateTimeOffset.TryParseExact(row[0], ["yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'", "yyyy-MM-dd'T'HH:mm:ss'Z'"],
                            CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var due))
                        return Failure(source, "horario UTC invalido");
                    dueTimes.Add(due);
                }
            }

            return new OpenBotState(busy.Count != 0, null, dueTimes.ToArray(), busy.ToArray());
        }
        catch (SqliteFailure error)
        {
            return Failure(source, $"SQLite {error.Code}");
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return Failure(source, error.GetType().Name);
        }
    }

    private static OpenBotState Failure(string source, string problem) =>
        new(true, $"{source}: {problem}", [], []);
}
