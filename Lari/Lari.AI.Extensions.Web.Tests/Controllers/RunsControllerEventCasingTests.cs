using System.Security.Claims;
using System.Text.Json;
using Lari.AI.Api.Controllers;
using Lari.AI.Api.Serialization;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Conversations.Infrastructure.InMemory;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Lari.AI.Runtime.Runs.Orchestration;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Controllers;

/// <summary>
/// The durable stores hand the data of a stored event back as a JSON element that keeps the casing of the code that published it
/// (PascalCase for a typed record); the history route must still answer with camelCase keys, as the live hub does.
/// </summary>
public sealed class RunsControllerEventCasingTests
{
    private const string Tenant = "t1";

    private static AgentRunEvent Event(AgentRunId runId, long sequence, AgentRunEventType type, object? data) =>
        new(type, "m", DateTimeOffset.UtcNow) { RunId = runId, TenantId = Tenant, Sequence = sequence, Data = data };

    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement;

    [Fact]
    public async Task TheHistoryRouteReturnsCamelCaseDataKeysForAStoredCompletedRun()
    {
        var runs = new InMemoryRunStore();
        var events = new InMemoryAgentRunEventStore();
        var runId = AgentRunId.Create();
        await runs.CreateAsync(new AgentRun(runId, AgentId.Create(), AgentVersionId.Create(), AgentRunState.Completed, "hi", Tenant, DateTimeOffset.UtcNow) { UserId = "u1" }, TestContext.Current.CancellationToken);
        await events.AppendAsync(Event(runId, 1, AgentRunEventType.RunCompleted, Json("""{"Output":"done","OutputTruncated":false,"alreadyCamel":1}""")), TestContext.Current.CancellationToken);
        await events.AppendAsync(Event(runId, 2, AgentRunEventType.OutputDeltaProduced, "plain text payload"), TestContext.Current.CancellationToken);

        var controller = new RunsController(
            Mock.Of<IAgentRunOrchestrator>(), new InMemoryAgentRegistry([]), Mock.Of<ISystemSettingsStore>(), runs, Mock.Of<IRunEventBus>(),
            events, new InMemoryChatStore(), Mock.Of<IRunCancellationStore>(), null!, Mock.Of<IAgentRuntime>(), NullLogger<RunsController>.Instance, null, null)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                        [new Claim(ClaimTypes.NameIdentifier, "u1"), new Claim(LariClaimTypes.TenantId, Tenant)], "test"))
                }
            }
        };

        var ok = Assert.IsType<OkObjectResult>(await controller.GetEvents(runId.Value));
        var wire = JsonSerializer.Serialize(ok.Value, new JsonSerializerOptions(JsonSerializerDefaults.Web) { Converters = { new AgentRunIdJsonConverter() } });
        using var document = JsonDocument.Parse(wire);
        var completed = document.RootElement[0].GetProperty("data");

        Assert.Equal("done", completed.GetProperty("output").GetString());
        Assert.False(completed.GetProperty("outputTruncated").GetBoolean());
        Assert.Equal(1, completed.GetProperty("alreadyCamel").GetInt32());
        Assert.False(completed.TryGetProperty("Output", out _));
        Assert.Equal("plain text payload", document.RootElement[1].GetProperty("data").GetString());
    }

    [Fact]
    public void OnlyTheFirstLevelIsRenamedSoCallerDataKeepsItsKeys()
    {
        var renamed = Assert.IsType<Dictionary<string, JsonElement>>(
            RunEventWireCasing.CamelCaseKeys(Json("""{"Arguments":{"CityName":"Rio"}}""")));

        Assert.True(renamed.ContainsKey("arguments"));
        Assert.True(renamed["arguments"].TryGetProperty("CityName", out _));
    }

    [Fact]
    public void ATypedOrMissingPayloadIsLeftAlone()
    {
        var typed = new { Output = "x" };

        Assert.Same(typed, RunEventWireCasing.CamelCaseKeys(typed));
        Assert.Null(RunEventWireCasing.CamelCaseKeys(null));
    }
}
