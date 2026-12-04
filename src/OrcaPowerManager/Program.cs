using System;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using OrcaPowerManager.Interop;
using OrcaPowerManager.OpenBot;

namespace OrcaPowerManager;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        Kernel32.TryAttachParentConsole();
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        string mode = args.Length == 0 ? "--dry-run" : args[0];
        string database = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "OpenBot", "openbot.db");
        int lead = 5;
        if (mode is not ("--dry-run" or "--monitor" or "--wake"))
            return Usage();
        for (int i = 1; i < args.Length; i += 2)
        {
            if (i + 1 >= args.Length || mode == "--wake")
                return Usage();
            switch (args[i])
            {
                case "--lead-minutes" when int.TryParse(args[i + 1], out int minutes) && minutes is >= 1 and <= 60:
                    lead = minutes;
                    break;
                case "--db" when mode == "--dry-run":
                    database = args[i + 1];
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

            var monitor = new OpenBotMonitor(new OpenBotReader(database), new WakePlan(TimeSpan.FromMinutes(lead)));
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

    internal static string SafeError(Exception error) => error switch
    {
        Win32Exception win32 => $"Win32 {win32.NativeErrorCode}",
        COMException com => $"COM 0x{com.HResult:X8}",
        _ => error.GetType().Name
    };

    private static int Usage()
    {
        Console.Error.WriteLine("Uso: OrcaPowerManager [--dry-run [--db caminho] | --monitor] [--lead-minutes 1..60]");
        return 2;
    }
}
