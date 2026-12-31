using System;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using OrcaPowerManager.Interop;
using OrcaPowerManager.OpenBot;
using OrcaPowerManager.Services;

namespace OrcaPowerManager;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        ConfigureConsole();
        string mode = NormalizeMode(args);
        string database = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "OpenBot", "openbot.db");
        string? logDirectory = null;
        int lead = mode == "--plan" ? 3 : 5;
        if (mode is not ("--dry-run" or "--monitor" or "--wake" or "--plan" or "--wake-check"))
            return Usage();
        for (int i = 1; i < args.Length; i += 2)
        {
            if (i + 1 >= args.Length || mode == "--wake" || mode == "--wake-check")
                return Usage();
            switch (args[i])
            {
                case "--lead-minutes" when int.TryParse(args[i + 1], out int minutes) && minutes is >= 1 and <= 60:
                    if (mode is "--dry-run" or "--monitor" or "--plan")
                        lead = minutes;
                    else
                        return Usage();
                    break;
                case "--db" when mode == "--dry-run":
                    database = args[i + 1];
                    break;
                case "--log-dir" when mode == "--dry-run" && !string.IsNullOrWhiteSpace(args[i + 1]):
                    logDirectory = args[i + 1];
                    break;
                default:
                    return Usage();
            }
        }

        try
        {
            if (mode == "--wake")
            {
                WakeTasks.StartMonitor();
                return 0;
            }

            if (mode is "--plan" or "--wake-check")
                return await RunLegacyOrcaCycle(mode, TimeSpan.FromMinutes(lead));

            if (mode == "--dry-run" && logDirectory != null)
                OpenBotMonitor.LogDirectory = logDirectory;

            string gracePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "OrcaPowerManager", "openbot-wake-grace.txt");
            var monitor = new OpenBotMonitor(new OpenBotReader(database),
                new WakePlan(TimeSpan.FromMinutes(lead), mode == "--monitor" ? gracePath : null));
            if (mode == "--dry-run")
                return monitor.DryRun();

            // The named object prevents multiple monitors in the same logon session.
            using var instance = new Mutex(false, @"Local\OrcaPowerManagerOpenBot", out bool created);
            if (!created)
                return 0;
            using var cancellation = new CancellationTokenSource();
            Console.CancelKeyPress += (_, eventArgs) =>
            {
                eventArgs.Cancel = true;
                cancellation.Cancel();
            };
            await monitor.Run(cancellation.Token);
            return 0;
        }
        catch (OperationCanceledException)
        {
            return 0;
        }
        catch (Exception error)
        {
            OpenBotMonitor.Log($"Erro fatal: {SafeError(error)}");
            return 1;
        }
    }

    internal static void ConfigureConsole()
    {
        Kernel32.TryAttachParentConsole();
        try
        {
            Console.OutputEncoding = System.Text.Encoding.UTF8;
        }
        catch (IOException)
        {
            // WinExe sem console anexado (ex: Agendador de Tarefas) nao possui handle de saida valido.
        }
    }

    internal static string NormalizeMode(string[] args) => args.Length == 0 ? "--dry-run" : args[0] switch
    {
        "plan" => "--plan",
        "wake-check" => "--wake-check",
        var mode => mode
    };

    private static async Task<int> RunLegacyOrcaCycle(string mode, TimeSpan lead)
    {
        var service = new PowerManagerService(new OrcaCliClient(), new TaskSchedulerService(), new UserActivityMonitor());
        if (mode == "--plan")
        {
            await service.PlanNextWakeAsync(lead);
            return 0;
        }

        using var cancellation = new CancellationTokenSource();
        Console.CancelKeyPress += (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            cancellation.Cancel();
        };
        bool completed = await service.RunWakeCycleAsync(
            TimeSpan.FromHours(2), TimeSpan.FromSeconds(30), cancellation.Token);
        return completed ? 0 : 1;
    }

    internal static string SafeError(Exception error) => error switch
    {
        Win32Exception win32 => $"Win32 {win32.NativeErrorCode}",
        COMException com => $"COM 0x{com.HResult:X8}",
        _ => error.GetType().Name
    };

    private static int Usage()
    {
        Console.Error.WriteLine("Uso: OrcaPowerManager [--dry-run [--db caminho] [--log-dir caminho] | --monitor [--lead-minutes 1..60] | --wake | plan [--lead-minutes 1..60] | --plan [--lead-minutes 1..60] | --wake-check]");
        return 2;
    }
}
