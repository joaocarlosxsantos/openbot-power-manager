using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace OrcaPowerManager.Models;

public class AgentListResponse
{
    [JsonPropertyName("ok")]
    public bool Ok { get; set; }

    [JsonPropertyName("result")]
    public AgentListResult? Result { get; set; }
}

public class AgentListResult
{
    [JsonPropertyName("agents")]
    public List<AgentItem> Agents { get; set; } = new();
}

public class AgentItem
{
    [JsonPropertyName("orcaSessionId")]
    public string OrcaSessionId { get; set; } = string.Empty;

    [JsonPropertyName("agent")]
    public string Agent { get; set; } = string.Empty;

    [JsonPropertyName("state")]
    public string State { get; set; } = string.Empty; // "working", "done"

    [JsonPropertyName("workspace")]
    public string? Workspace { get; set; }

    [JsonPropertyName("title")]
    public string? Title { get; set; }
}

public class WorkerListResponse
{
    [JsonPropertyName("ok")]
    public bool Ok { get; set; }

    [JsonPropertyName("result")]
    public WorkerListResult? Result { get; set; }
}

public class WorkerListResult
{
    [JsonPropertyName("workers")]
    public List<WorkerItem> Workers { get; set; } = new();
}

public class WorkerItem
{
    [JsonPropertyName("dispatchId")]
    public string DispatchId { get; set; } = string.Empty;

    [JsonPropertyName("taskId")]
    public string TaskId { get; set; } = string.Empty;

    [JsonPropertyName("state")]
    public string State { get; set; } = string.Empty; // "running", "succeeded", "failed"

    [JsonPropertyName("liveness")]
    public string Liveness { get; set; } = string.Empty; // "alive", "exited", "unverifiable"
}
