using System;
using System.Diagnostics;
using System.Linq;
using System.ServiceProcess;
using OrcaPowerManager.Interop;

namespace OrcaPowerManager.Services;

public class UserActivityMonitor : IUserActivityMonitor
{
    private static readonly string[] ProtectedProcessNames =
    {
        "VALORANT-Win64-Shipping",
        "RiotClientServices",
        "LeagueClient",
        "cs2",
        "dota2",
        "steam",
        "FortniteClient-Win64-Shipping"
    };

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
        // 1. Verificar processos por nome
        var processes = Process.GetProcesses();
        foreach (var p in processes)
        {
            try
            {
                if (ProtectedProcessNames.Any(name => string.Equals(p.ProcessName, name, StringComparison.OrdinalIgnoreCase)))
                {
                    return true;
                }
            }
            catch
            {
                // Processos com acesso negado são ignorados
            }
        }

        // 2. Verificar serviço Vanguard (vgc)
        try
        {
            using var vgc = new ServiceController("vgc");
            if (vgc.Status == ServiceControllerStatus.Running)
            {
                return true;
            }
        }
        catch
        {
            // Se o serviço não estiver instalado ou não puder ser consultado, segue normal
        }

        return false;
    }
}
