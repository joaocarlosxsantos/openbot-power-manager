using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace OrcaPowerManager.Models;

public class AutomationListResponse
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("ok")]
    public bool Ok { get; set; }

    [JsonPropertyName("result")]
    public AutomationResult? Result { get; set; }
}

public class AutomationResult
{
    [JsonPropertyName("automations")]
    public List<AutomationItem> Automations { get; set; } = new();
}

public class AutomationItem
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("prompt")]
    public string? Prompt { get; set; }

    [JsonPropertyName("agentId")]
    public string? AgentId { get; set; }

    [JsonPropertyName("timezone")]
    public string? Timezone { get; set; }

    [JsonPropertyName("rrule")]
    public string? Rrule { get; set; }

    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; }

    [JsonPropertyName("nextRunAt")]
    public long? NextRunAtEpochMs { get; set; }

    [JsonIgnore]
    public DateTimeOffset? NextRunAt => NextRunAtEpochMs.HasValue
        ? DateTimeOffset.FromUnixTimeMilliseconds(NextRunAtEpochMs.Value)
        : null;

    [JsonPropertyName("missedRunPolicy")]
    public string? MissedRunPolicy { get; set; }

    [JsonPropertyName("missedRunGraceMinutes")]
    public int? MissedRunGraceMinutes { get; set; }
}

public class AutomationRunsResponse
{
    [JsonPropertyName("ok")]
    public bool Ok { get; set; }

    [JsonPropertyName("result")]
    public AutomationRunsResult? Result { get; set; }
}

public class AutomationRunsResult
{
    [JsonPropertyName("runs")]
    public List<AutomationRunItem> Runs { get; set; } = new();
}

public class AutomationRunItem
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("automationId")]
    public string AutomationId { get; set; } = string.Empty;

    [JsonPropertyName("title")]
    public string? Title { get; set; }

    [JsonPropertyName("status")]
    public string Status { get; set; } = string.Empty; // "pending", "dispatched", "running", "completed", "skipped_precheck", "failed"
}
