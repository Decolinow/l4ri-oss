using Lari.AI.Core.ChannelApprovals;
using Xunit;

namespace Lari.AI.ContractTests;

/// <summary>Behavior every pair of channel approval stores must have. Each test uses a fresh tenant.</summary>
public abstract class ChannelApprovalStoreContractTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 5, 6, 7, 8, 9, TimeSpan.Zero);

    private readonly string _tenant = Guid.NewGuid().ToString("N");
    private (IChannelApprovalPromptStore Prompts, IChannelSenderLinkStore Links)? _stores;

    protected abstract Task<(IChannelApprovalPromptStore Prompts, IChannelSenderLinkStore Links)?> CreateStoresAsync();

    protected virtual ValueTask DisposeStoresAsync() => ValueTask.CompletedTask;

    public async ValueTask InitializeAsync() => _stores = await CreateStoresAsync();

    public ValueTask DisposeAsync() => DisposeStoresAsync();

    [Fact]
    public async Task OneOpenPromptPerConversation()
    {
        if (_stores is not { Prompts: var store }) return;
        var token = TestContext.Current.CancellationToken;
        var first = Prompt();
        var second = Prompt();

        await store.TryOpenAsync(first, token);
        var (opened, superseded) = await store.TryOpenAsync(second, token);

        Assert.True(opened);
        Assert.Equal(first.Id, superseded!.Id);
        Assert.Equal(second.Id, (await store.GetOpenAsync(second.Conversation, token))!.Id);
    }

    [Fact]
    public async Task AStateChangeHappensOnce_AndTheDecidingMessageIsFound()
    {
        if (_stores is not { Prompts: var store }) return;
        var token = TestContext.Current.CancellationToken;
        var prompt = Prompt();
        await store.TryOpenAsync(prompt, token);

        var results = await Task.WhenAll(Enumerable.Range(0, 5).Select(async index => await store.TryDecideAsync(
            _tenant, prompt.Id, ChannelApprovalPromptState.Open, ChannelApprovalPromptState.Approved, $"in-{index}", Now, token)));

        Assert.Single(results, won => won);
        var winner = Array.IndexOf(results, true);
        Assert.Equal(prompt.Id, (await store.GetByDecidingMessageAsync(prompt.Conversation, $"in-{winner}", token))!.Id);
        Assert.Null(await store.GetOpenAsync(prompt.Conversation, token));
        Assert.False(await store.TryDecideAsync(
            "other", prompt.Id, ChannelApprovalPromptState.Approved, ChannelApprovalPromptState.Superseded, null, Now, token));
    }

    [Fact]
    public async Task DuePromptsExpire_AndAnInvalidReplyCountsOnce()
    {
        if (_stores is not { Prompts: var store }) return;
        var token = TestContext.Current.CancellationToken;
        var prompt = Prompt();
        await store.TryOpenAsync(prompt, token);

        Assert.Equal(1, await store.RecordInvalidReplyAsync(_tenant, prompt.Id, "in-1", token));
        Assert.Equal(1, await store.RecordInvalidReplyAsync(_tenant, prompt.Id, "in-1", token));
        Assert.Equal(2, await store.RecordInvalidReplyAsync(_tenant, prompt.Id, "in-2", token));
        await store.ExpireDueAsync(prompt.ExpiresAt, token);

        Assert.Equal(ChannelApprovalPromptState.Expired, (await store.GetLatestAsync(prompt.Conversation, token))!.State);
    }

    [Fact]
    public async Task OneActiveLinkPerSender_RevocationFreesIt()
    {
        if (_stores is not { Links: var store }) return;
        var token = TestContext.Current.CancellationToken;
        var link = Link();

        Assert.True(await store.TryAddAsync(link, token));
        Assert.False(await store.TryAddAsync(Link(), token));
        Assert.Null(await store.RevokeAsync("other", link.Id, "admin", Now, token));
        Assert.True((await store.RevokeAsync(_tenant, link.Id, "admin", Now, token))!.Revoked);

        Assert.Null(await store.FindActiveAsync(_tenant, "fake", "account", "sender", token));
        Assert.True(await store.TryAddAsync(Link(), token));
        Assert.Equal(2, (await store.ListAsync(_tenant, token)).Count);
    }

    [Fact]
    public async Task ALinkIsUpdatedByOneWriter_AndOnlyAnActiveOneSpeaks()
    {
        if (_stores is not { Links: var store }) return;
        var token = TestContext.Current.CancellationToken;
        var link = Link() with { State = ChannelSenderLinkState.AwaitingConfirmation };
        await store.TryAddAsync(link, token);

        Assert.Null(await store.FindActiveAsync(_tenant, "fake", "account", "sender", token));
        Assert.Equal(link.Id, (await store.FindBySenderAsync(_tenant, "fake", "account", "sender", token))!.Id);

        var active = link with { State = ChannelSenderLinkState.Active, BusinessScopedUserId = "BR.1" };
        Assert.True(await store.TryUpdateAsync(active, token));
        Assert.False(await store.TryUpdateAsync(active, token));
        Assert.Equal(link.Id, (await store.FindActiveAsync(_tenant, "fake", "account", "BR.1", token))!.Id);
        Assert.Contains(await store.ListActiveByChannelAsync("fake", token), item => item.Id == link.Id);

        var revoked = await store.RevokeAsync(_tenant, link.Id, "admin", Now, token);
        Assert.Equal(ChannelSenderLinkState.Revoked, revoked!.State);
        Assert.False(await store.TryUpdateAsync(revoked with { Revoked = false }, token));
    }

    private ChannelApprovalPrompt Prompt() => new()
    {
        Id = Guid.CreateVersion7(), TenantId = _tenant, Channel = "fake", ChannelAccountId = "account",
        ExternalConversationId = "conversation", SenderId = "sender", ApproverUserId = "user", RootRunId = Guid.NewGuid(),
        TargetRunId = Guid.NewGuid(), ToolCallId = "call-1", ToolName = "Tool", ArgumentsHash = "a", PromptHash = "p",
        CreatedAt = Now, ExpiresAt = Now.AddHours(1)
    };

    private ChannelSenderLink Link() => new()
    {
        Id = Guid.CreateVersion7(), TenantId = _tenant, Channel = "fake", ChannelAccountId = "account", SenderId = "sender",
        UserId = "user", CreatedBy = "admin", CreatedAt = Now
    };
}
