using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using OrcaPowerManager.Models;

namespace OrcaPowerManager.Services;

public class OrcaCliClient : IOrcaCliClient
{
    private readonly string _orcaPath;
    private static readonly Regex SafeIdRegex = new(@"^[a-zA-Z0-9_-]{1,128}$", RegexOptions.Compiled);
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public OrcaCliClient()
    {
        _orcaPath = ResolveOrcaPath();
    }

    private static string ResolveOrcaPath()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string defaultPath = Path.Combine(localAppData, @"Programs\orca\resources\bin\orca.cmd");

        if (File.Exists(defaultPath))
        {
            return defaultPath;
        }

        return "orca.cmd";
    }

    private async Task<(int ExitCode, string Stdout, string Stderr)> RunCommandAsync(string arguments)
    {
        var psi = new ProcessStartInfo
        {
            FileName = _orcaPath,
            Arguments = arguments,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        using var process = new Process { StartInfo = psi };
        process.Start();

        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();

        await process.WaitForExitAsync();

        string stdout = await stdoutTask;
        string stderr = await stderrTask;

        return (process.ExitCode, stdout, stderr);
    }

    public async Task<List<AutomationItem>> GetAutomationsAsync()
    {
        var result = await RunCommandAsync("automations list --json");
        if (result.ExitCode != 0 || string.IsNullOrWhiteSpace(result.Stdout))
        {
            return new List<AutomationItem>();
        }

        try
        {
            var response = JsonSerializer.Deserialize<AutomationListResponse>(result.Stdout, JsonOptions);
            return response?.Result?.Automations ?? new List<AutomationItem>();
        }
        catch
        {
            return new List<AutomationItem>();
        }
    }

    public async Task<List<AutomationRunItem>> GetRecentRunsAsync(int limit = 5)
    {
        var result = await RunCommandAsync($"automations runs --limit {limit} --json");
        if (result.ExitCode != 0 || string.IsNullOrWhiteSpace(result.Stdout))
        {
            return new List<AutomationRunItem>();
        }

        try
        {
            var response = JsonSerializer.Deserialize<AutomationRunsResponse>(result.Stdout, JsonOptions);
            return response?.Result?.Runs ?? new List<AutomationRunItem>();
        }
        catch
        {
            return new List<AutomationRunItem>();
        }
    }

    public async Task<List<AgentItem>> GetAgentsAsync()
    {
        var result = await RunCommandAsync("agent list --json");
        if (result.ExitCode != 0 || string.IsNullOrWhiteSpace(result.Stdout))
        {
            return new List<AgentItem>();
        }

        try
        {
            var response = JsonSerializer.Deserialize<AgentListResponse>(result.Stdout, JsonOptions);
            return response?.Result?.Agents ?? new List<AgentItem>();
        }
        catch
        {
            return new List<AgentItem>();
        }
    }

    public async Task<List<WorkerItem>> GetWorkersAsync()
    {
        var result = await RunCommandAsync("orchestration worker-list --json");
        if (result.ExitCode != 0 || string.IsNullOrWhiteSpace(result.Stdout))
        {
            return new List<WorkerItem>();
        }

        try
        {
            var response = JsonSerializer.Deserialize<WorkerListResponse>(result.Stdout, JsonOptions);
            return response?.Result?.Workers ?? new List<WorkerItem>();
        }
        catch
        {
            return new List<WorkerItem>();
        }
    }

    private async Task<bool> IsOrcaAppRunningAsync()
    {
        var result = await RunCommandAsync("status --json");
        if (result.ExitCode != 0 || string.IsNullOrWhiteSpace(result.Stdout))
        {
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(result.Stdout);
            var root = doc.RootElement;
            if (!root.TryGetProperty("ok", out var okProp) || okProp.ValueKind != JsonValueKind.True)
            {
                return false;
            }

            if (root.TryGetProperty("result", out var resultProp) &&
                resultProp.TryGetProperty("app", out var appProp) &&
                appProp.TryGetProperty("running", out var runningProp))
            {
                return runningProp.ValueKind == JsonValueKind.True;
            }

            return false;
        }
        catch
        {
            return false;
        }
    }

    public async Task<bool> EnsureOrcaOpenAsync()
    {
        if (await IsOrcaAppRunningAsync())
        {
            return true;
        }

        var result = await RunCommandAsync("open --json");
        return result.ExitCode == 0;
    }

    public async Task<bool> RunAutomationAsync(string automationId)
    {
        if (string.IsNullOrWhiteSpace(automationId) || !SafeIdRegex.IsMatch(automationId))
        {
            Logger.Log($"[SEGURANÇA] ID de automação inválido rejeitado: '{automationId}'.");
            return false;
        }

        var result = await RunCommandAsync($"automations run {automationId} --json");
        return result.ExitCode == 0;
    }

    public async Task<bool> HasActiveAgentsOrWorkersAsync()
    {
        // 1. Verificar se há automações em andamento (pending, dispatched, running)
        var recentRuns = await GetRecentRunsAsync(5);
        if (recentRuns.Any(r => string.Equals(r.Status, "pending", StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(r.Status, "dispatched", StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(r.Status, "running", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        // 2. Verificar se há workers de orquestração vivos e rodando
        var workers = await GetWorkersAsync();
        if (workers.Any(w => string.Equals(w.Liveness, "alive", StringComparison.OrdinalIgnoreCase) &&
                             string.Equals(w.State, "running", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return false;
    }
}
