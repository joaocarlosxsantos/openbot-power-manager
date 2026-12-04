using System;
using System.IO;

namespace OrcaPowerManager.Services;

public static class Logger
{
    private static readonly string LogDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        @".orca\logs");
    private static readonly string LogPath = Path.Combine(LogDir, "power-manager.log");
    private static readonly object LockObj = new();

    static Logger()
    {
        try
        {
            if (!Directory.Exists(LogDir))
            {
                Directory.CreateDirectory(LogDir);
            }
        }
        catch { }
    }

    public static void Log(string message)
    {
        string timestamped = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}";

        try
        {
            Console.WriteLine(timestamped);
        }
        catch { }

        try
        {
            lock (LockObj)
            {
                File.AppendAllText(LogPath, timestamped + Environment.NewLine);
            }
        }
        catch { }
    }
}
