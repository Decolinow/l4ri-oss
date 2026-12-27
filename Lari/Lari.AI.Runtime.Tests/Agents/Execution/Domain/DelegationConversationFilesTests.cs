using System.Text;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Files;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Microsoft.Extensions.AI;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

/// <summary>A delegated agent is told which files the user attached to the conversation, in this turn or an earlier one.</summary>
public sealed class DelegationConversationFilesTests : IDisposable
{
    private const string Session = "7d1f4a52-0c8e-4a6b-8d0f-2b9a6c3e1f47";
    private const string Task_ = "Register the invoice.";
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"lari-delegated-files-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }

    [Theory]
    [InlineData("user-1", true)]
    [InlineData("user-2", false)]
    public async Task TheChild_SeesOnlyTheFilesOfTheSameUsersConversation(string runUser, bool sees)
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(_directory);
        var files = new LocalAgentFileStore(_directory);
        await using var content = new MemoryStream(Encoding.UTF8.GetBytes("invoice 7"));
        // Attached in an earlier turn: the delegating request carries no manifest of its own.
        var saved = await files.SaveAsync(content, "invoice.txt", "text/plain", "tenant-a", "user-1", ct);
        await files.AttachToSessionAsync(saved.FileId, "tenant-a", "user-1", Session, ct);

        var target = AgentDefinitions.CreateDefault("Report Writer", "Writes reports.") with { TenantId = "tenant-a" };
        var parent = AgentDefinitions.CreateDefault("Coordinator", "Routes work.", delegationTargets: [target.Id]) with { TenantId = "tenant-a" };
        var client = new Mock<IChatClient>();
        client.SetupSequence(candidate => candidate.GetStreamingResponseAsync(
                It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .Returns(Updates(new FunctionCallContent("call_1", "delegate_to_report_writer", new Dictionary<string, object?> { ["task"] = Task_ })))
            .Returns(Updates(new TextContent("Child done.")))
            .Returns(Updates(new TextContent("Parent done.")));
        var runStore = new InMemoryRunStore();
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: new InMemoryAgentRegistry([parent, target]),
            chatClientProvider: new DefaultChatClientProvider(client.Object),
            runStore: runStore,
            agentFileStore: files);

        var events = await runtime.RunAsync(
            new AgentRunRequest(parent.Id, "Now register it") { TenantId = "tenant-a", UserId = runUser, WorkspaceSessionId = Session }, ct)
            .ToListAsync(ct);

        var started = events.First(item => item.Type == AgentRunEventType.DelegationStarted);
        var childId = System.Text.Json.JsonSerializer.SerializeToElement(started.Data).GetProperty("childRunId").GetGuid();
        var child = await runStore.GetAsync(new AgentRunId(childId), "tenant-a", ct);
        Assert.Equal(sees, child!.Input.Contains(saved.FileId, StringComparison.Ordinal));
        Assert.EndsWith(Task_, child.Input, StringComparison.Ordinal);
        Assert.Equal(Task_, child.InputPreview);
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> Updates(AIContent content)
    {
        yield return new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = { content } };
        await Task.Yield();
    }
}
