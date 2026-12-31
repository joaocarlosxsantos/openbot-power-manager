using System;
using System.IO;
using System.Runtime.CompilerServices;
using OrcaPowerManager.OpenBot;
using OrcaPowerManager.Services;

namespace OrcaPowerManager.Tests;

internal static class TestLogIsolation
{
    internal static readonly string LogDir = Path.Combine(
        Path.GetTempPath(),
        $"OrcaPowerManager.Tests-{Guid.NewGuid():N}");

    [ModuleInitializer]
    internal static void Initialize()
    {
        Logger.LogPath = Path.Combine(LogDir, "power-manager.log");
        OpenBotMonitor.LogDirectory = LogDir;
    }
}
