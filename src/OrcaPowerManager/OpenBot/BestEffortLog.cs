using System;
using System.IO;
using System.Text;
using System.Threading;

namespace OrcaPowerManager.OpenBot;

internal static class BestEffortLog
{
    private static readonly string MutexName = "Local\\OrcaPowerManagerLogWriter";

    public static bool TryAppend(string path, string line)
    {
        Mutex? gate = null;
        bool ownsMutex = false;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            gate = new Mutex(false, MutexName);
            try { ownsMutex = gate.WaitOne(TimeSpan.FromMilliseconds(500)); }
            catch (AbandonedMutexException) { ownsMutex = true; }
            if (!ownsMutex)
                return false;

            using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            using var writer = new StreamWriter(stream, new UTF8Encoding(false));
            writer.WriteLine(line);
            writer.Flush();
            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
        finally
        {
            if (ownsMutex)
            {
                try { gate!.ReleaseMutex(); }
                catch (ApplicationException) { }
            }
            gate?.Dispose();
        }
    }
}
