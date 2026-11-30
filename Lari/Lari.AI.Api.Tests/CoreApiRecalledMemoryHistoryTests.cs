using System.Net.Http.Json;
using System.Text.Json;
using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Core.Conversations.Ports;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Api.Tests;

public sealed partial class CoreApiLargeChatInputJourneyTests
{
    /// <summary>The recalled-memory block is stored with the turn so it can be resent, but it is not part of what the person wrote.</summary>
    [Fact]
    public async Task TheRecalledMemoryBlockStoredWithATurn_IsNotShownInTheConversationHistory()
    {
        var workspace = NewWorkspace();
        var model = new ScriptedModel(_ => Answer("ok"));
        await using var factory = Factory(workspace, model);
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        await EnableProviderAsync(tenant.Client);
        var ct = TestContext.Current.CancellationToken;
        var agent = await CreateAgentAsync(tenant.Client, [], ct);
        var run = await StartAsync(tenant.Client, agent, "first turn", null, ct);
        await WaitAsync(factory, run.RunId, ct);
        var visible = await tenant.Client.GetFromJsonAsync<JsonElement>($"/api/lari/sessions/{run.SessionId}/history", ct);

        await factory.Services.GetRequiredService<IChatMessageStore>().AddAsync(
            new ChatMessageRecord(Guid.NewGuid(), run.SessionId, ChatRole.User, DateTimeOffset.UtcNow)
            {
                TenantId = tenant.TenantId,
                Content = "<DURABLE_MEMORY_CONTEXT>\nrecalled",
                Metadata = new Dictionary<string, string> { [ChatMessageKinds.MetadataKey] = ChatMessageKinds.RecalledMemory }
            },
            ct);
        var after = await tenant.Client.GetFromJsonAsync<JsonElement>($"/api/lari/sessions/{run.SessionId}/history", ct);

        Assert.Equal(visible.GetArrayLength(), after.GetArrayLength());
        Assert.DoesNotContain(after.EnumerateArray(), item => item.GetProperty("content").GetString()!.Contains("DURABLE_MEMORY_CONTEXT", StringComparison.Ordinal));
    }
}
