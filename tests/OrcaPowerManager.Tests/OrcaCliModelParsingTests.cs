using System;
using System.Text.Json;
using OrcaPowerManager.Models;
using Xunit;

namespace OrcaPowerManager.Tests;

public class OrcaCliModelParsingTests
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    [Fact]
    public void Should_Deserialize_AutomationList_Correctly()
    {
        string json = @"
        {
          ""id"": ""req-123"",
          ""ok"": true,
          ""result"": {
            ""automations"": [
              {
                ""id"": ""auto-1"",
                ""name"": ""Briefing matinal"",
                ""enabled"": true,
                ""nextRunAt"": 1796040000000,
                ""timezone"": ""America/Sao_Paulo"",
                ""missedRunPolicy"": ""run_once_within_grace"",
                ""missedRunGraceMinutes"": 720
              },
              {
                ""id"": ""auto-2"",
                ""name"": ""Busca de vagas"",
                ""enabled"": false,
                ""nextRunAt"": null
              }
            ]
          }
        }";

        var response = JsonSerializer.Deserialize<AutomationListResponse>(json, JsonOptions);

        Assert.NotNull(response);
        Assert.True(response.Ok);
        Assert.NotNull(response.Result);
        Assert.Equal(2, response.Result.Automations.Count);

        var first = response.Result.Automations[0];
        Assert.Equal("auto-1", first.Id);
        Assert.Equal("Briefing matinal", first.Name);
        Assert.True(first.Enabled);
        Assert.NotNull(first.NextRunAt);
        Assert.Equal(1796040000000, first.NextRunAtEpochMs);
    }

    [Fact]
    public void Should_Deserialize_AgentList_Correctly()
    {
        string json = @"
        {
          ""ok"": true,
          ""result"": {
            ""agents"": [
              {
                ""orcaSessionId"": ""sess-1"",
                ""agent"": ""antigravity"",
                ""state"": ""working"",
                ""workspace"": ""Workspace 1""
              },
              {
                ""orcaSessionId"": ""sess-2"",
                ""agent"": ""claude"",
                ""state"": ""done"",
                ""workspace"": ""Workspace 2""
              }
            ]
          }
        }";

        var response = JsonSerializer.Deserialize<AgentListResponse>(json, JsonOptions);

        Assert.NotNull(response);
        Assert.True(response.Ok);
        Assert.NotNull(response.Result);
        Assert.Equal(2, response.Result.Agents.Count);

        Assert.Equal("working", response.Result.Agents[0].State);
        Assert.Equal("done", response.Result.Agents[1].State);
    }

    [Fact]
    public void Should_Deserialize_WorkerList_Correctly()
    {
        string json = @"
        {
          ""ok"": true,
          ""result"": {
            ""workers"": [
              {
                ""dispatchId"": ""ctx-1"",
                ""taskId"": ""task-1"",
                ""state"": ""running"",
                ""liveness"": ""alive""
              },
              {
                ""dispatchId"": ""ctx-2"",
                ""taskId"": ""task-2"",
                ""state"": ""succeeded"",
                ""liveness"": ""exited""
              }
            ]
          }
        }";

        var response = JsonSerializer.Deserialize<WorkerListResponse>(json, JsonOptions);

        Assert.NotNull(response);
        Assert.True(response.Ok);
        Assert.NotNull(response.Result);
        Assert.Equal(2, response.Result.Workers.Count);

        Assert.Equal("alive", response.Result.Workers[0].Liveness);
        Assert.Equal("exited", response.Result.Workers[1].Liveness);
    }
}
