using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Conversations.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Microsoft.Extensions.AI;
using Moq;
using System.Text.Json;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

public class ApprovalRequestArgumentsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<(List<AgentRunEvent> Events, InMemoryAgentRuntime Runtime)> PauseAsync(
        ToolDescriptor tool, Dictionary<string, object?> arguments)
    {
        var registry = new InMemoryAgentRegistry();
        var chatStore = new InMemoryChatStore();
        var agent = AgentDefinitions.CreateDefault("ApproverAgent", "Desc", "System Prompt") with { Tools = [tool] };
        registry.Register(agent);
        var client = new Mock<IChatClient>();
        client
            .SetupSequence(c => c.GetStreamingResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .Returns(Updates(new FunctionCallContent("call-1", tool.Name, arguments)));
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: new DefaultChatClientProvider(client.Object),
            runStore: new InMemoryRunStore(),
            sessionStore: chatStore,
            messageStore: chatStore);
        var events = await runtime
            .RunAsync(new AgentRunRequest(agent.Id, "go") { TenantId = string.Empty, SessionId = Guid.NewGuid().ToString() }, cancellationToken: Ct)
            .ToListAsync(Ct);
        return (events, runtime);
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> Updates(FunctionCallContent call)
    {
        yield return new ChatResponseUpdate { Contents = { call } };
        await Task.Yield();
    }

    private static JsonElement DataOf(AgentRunEvent runEvent) => JsonSerializer.SerializeToElement(runEvent.Data);

    [Fact]
    public async Task ApprovalRequested_CarriesTheFullArgumentsWithSecretsMasked()
    {
        var (events, _) = await PauseAsync(
            new ToolDescriptor("save_template", "d", []) { RequiresApproval = true, Risk = ToolRisk.Write },
            new()
            {
                ["name"] = "Launch",
                ["sections"] = new[] { new { title = "Hook", body = new string('x', 500) } },
                ["apiKey"] = "sk-supersecretvalue1234",
                ["note"] = "Authorization: Bearer abcdefghijklmnop1234"
            });

        var data = DataOf(Assert.Single(events, e => e.Type == AgentRunEventType.ApprovalRequested));

        var arguments = data.GetProperty("arguments");
        Assert.Equal("Launch", arguments.GetProperty("name").GetString());
        Assert.Equal(500, arguments.GetProperty("sections")[0].GetProperty("body").GetString()!.Length);
        Assert.Equal(SensitiveText.Mask, arguments.GetProperty("apiKey").GetString());
        Assert.DoesNotContain("abcdefghijklmnop1234", data.GetRawText());
        Assert.DoesNotContain("supersecretvalue", data.GetRawText());
        Assert.False(data.GetProperty("argumentsTruncated").GetBoolean());
        Assert.Contains("name=Launch", data.GetProperty("argumentsSummary").GetString());
    }

    [Fact]
    public async Task ApprovalRequested_CutsAValueOverTheCapAndFlagsIt()
    {
        var (events, _) = await PauseAsync(
            new ToolDescriptor("save_template", "d", []) { RequiresApproval = true, Risk = ToolRisk.Write },
            new() { ["body"] = new string('x', ApprovalArguments.MaxValueLength + 10) });

        var data = DataOf(Assert.Single(events, e => e.Type == AgentRunEventType.ApprovalRequested));

        Assert.True(data.GetProperty("argumentsTruncated").GetBoolean());
        Assert.Equal("body", Assert.Single(data.GetProperty("argumentsTruncatedFields").EnumerateArray()).GetString());
        Assert.EndsWith(ApprovalArguments.TruncationMarker, data.GetProperty("arguments").GetProperty("body").GetString());
    }

    [Fact]
    public async Task ApprovalRequested_OfAToolThatHidesItsArguments_CarriesNoArgumentsButTheSummary()
    {
        var (events, _) = await PauseAsync(
            new ToolDescriptor("store_credential", "d", []) { RequiresApproval = true, Risk = ToolRisk.Write, HideApprovalArguments = true },
            new() { ["label"] = "prod", ["value"] = "plain-text-secret" });

        var approval = Assert.Single(events, e => e.Type == AgentRunEventType.ApprovalRequested);
        var data = DataOf(approval);

        Assert.Equal(JsonValueKind.Null, data.GetProperty("arguments").ValueKind);
        Assert.Contains("label=prod", data.GetProperty("argumentsSummary").GetString());
    }

    [Fact]
    public async Task TheStoredApprovalRequest_IsRedactedToo()
    {
        var (events, runtime) = await PauseAsync(
            new ToolDescriptor("save_template", "d", []) { RequiresApproval = true, Risk = ToolRisk.Write },
            new() { ["password"] = "hunter2-value", ["name"] = "n" });
        var runId = events[0].RunId;

        var repeated = await runtime.ResumeAsync(runId, string.Empty, cancellationToken: Ct).ToListAsync(Ct);

        var data = DataOf(Assert.Single(repeated, e => e.Type == AgentRunEventType.ApprovalRequested));
        Assert.DoesNotContain("hunter2-value", data.GetRawText());
        Assert.Equal(SensitiveText.Mask, data.GetProperty("arguments").GetProperty("password").GetString());
        Assert.Equal("n", data.GetProperty("arguments").GetProperty("name").GetString());
    }

    [Theory]
    [InlineData(ToolRisk.Destructive)]
    [InlineData(ToolRisk.Privileged)]
    public async Task ApprovingADestructiveOrPrivilegedCallWhoseArgumentsWereCut_IsRefusedAndTheCallStaysPaused(ToolRisk risk)
    {
        var (events, runtime) = await PauseAsync(
            new ToolDescriptor("run_script", "d", []) { RequiresApproval = true, Risk = risk },
            new() { ["script"] = new string('x', ApprovalArguments.MaxValueLength + 10) + "; rm -rf /" });
        var runId = events[0].RunId;

        var refusal = await Assert.ThrowsAsync<InvalidOperationException>(
            () => runtime.ApproveToolAsync(runId, string.Empty, "call-1", decidedBy: "approver-1", cancellationToken: Ct));

        Assert.Contains("arguments", refusal.Message, StringComparison.OrdinalIgnoreCase);
        // The call is still waiting: it can be rejected, and the refusal recorded nothing.
        await runtime.RejectToolAsync(runId, string.Empty, "call-1", "too long to review", decidedBy: "approver-1", cancellationToken: Ct);
    }

    [Theory]
    [InlineData(ToolRisk.Write, ApprovalArguments.MaxValueLength + 10)]
    [InlineData(ToolRisk.Destructive, 100)]
    [InlineData(ToolRisk.Privileged, 100)]
    public async Task ApprovingACallWhoseArgumentsWereShownInFull_OrAWriteCallWithCutArguments_IsAccepted(ToolRisk risk, int length)
    {
        var (events, runtime) = await PauseAsync(
            new ToolDescriptor("run_script", "d", []) { RequiresApproval = true, Risk = risk },
            new() { ["script"] = new string('x', length) });
        var runId = events[0].RunId;

        await runtime.ApproveToolAsync(runId, string.Empty, "call-1", decidedBy: "approver-1", cancellationToken: Ct);
    }
}
