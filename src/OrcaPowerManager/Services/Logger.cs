using System;
using System.IO;

namespace OrcaPowerManager.Services;

public static class Logger
{
    internal static string LogPath { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        @".orca\logs",
        "power-manager.log");
    private static readonly object LockObj = new();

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
                string path = LogPath;
                string? dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                File.AppendAllText(path, timestamped + Environment.NewLine);
            }
        }
        catch { }
    }
}
