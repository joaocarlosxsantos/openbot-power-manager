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

    public bool IsGameOrProtectedProcessRunning()
    {
        var processes = Process.GetProcesses();
        foreach (var p in processes)
        {
            try
            {
                if (IsGameProcess(p.ProcessName))
                {
                    return true;
                }
            }
            catch
            {
                // Processos com acesso negado são ignorados
            }
        }

        return false;
    }
}
