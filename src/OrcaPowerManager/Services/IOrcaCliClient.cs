using System.Collections.Generic;
using System.Threading.Tasks;
using OrcaPowerManager.Models;

namespace OrcaPowerManager.Services;

public interface IOrcaCliClient
{
    Task<List<AutomationItem>> GetAutomationsAsync();
    Task<List<AutomationRunItem>> GetRecentRunsAsync(int limit = 5);
    Task<List<AgentItem>> GetAgentsAsync();
    Task<List<WorkerItem>> GetWorkersAsync();
    Task<bool> EnsureOrcaOpenAsync();
    Task<bool> RunAutomationAsync(string automationId);
    Task<bool> HasActiveAgentsOrWorkersAsync();
}
