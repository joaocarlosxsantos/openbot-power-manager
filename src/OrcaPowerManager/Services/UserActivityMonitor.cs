using System;
using System.Diagnostics;
using System.Linq;
using OrcaPowerManager.Interop;

namespace OrcaPowerManager.Services;

public class UserActivityMonitor : IUserActivityMonitor
{
    // Só jogos: launchers e serviços (Riot Client, Steam, vgc) ficam em segundo plano e não bloqueiam.
    private static readonly string[] GameProcessNames =
    {
        "VALORANT-Win64-Shipping",
        "League of Legends",
        "cs2",
        "dota2",
        "FortniteClient-Win64-Shipping"
    };

    internal static bool IsGameProcess(string processName) =>
        GameProcessNames.Contains(processName, StringComparer.OrdinalIgnoreCase);

    public TimeSpan GetIdleDuration()
    {
        return User32.GetIdleTime();
    }

    public bool IsUserIdle(TimeSpan threshold)
    {
        return GetIdleDuration() >= threshold;
    }

    public bool IsGameOrProtectedProcessRunning() =>
        HasGameProcess(Process.GetProcesses());

    internal static bool HasGameProcess(Process[] processes, Func<Process, string>? getName = null)
    {
        getName ??= static p => p.ProcessName;
        try
        {
            foreach (var p in processes)
            {
                try
                {
                    if (IsGameProcess(getName(p)))
                        return true;
                }
                catch
                {
                    // Processos com acesso negado são ignorados
                }
            }

            return false;
        }
        finally
        {
            foreach (var p in processes)
                p.Dispose();
        }
    }
}
