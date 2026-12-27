using System.Diagnostics.Metrics;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Memory.Application;
using Lari.AI.Runtime.Memory.Infrastructure.InMemory;
using Microsoft.Extensions.AI;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Memory.Domain;

public sealed class MemoryAutoInjectTests
{
    private static async Task<(MemoryContextInjector Injector, Mock<IMemoryService> Service, List<string> Queries)> CreateAsync(
        MemoryRankingPolicy policy,
        IReadOnlyList<MemorySearchResult>? results = null)
    {
        var queries = new List<string>();
        var service = new Mock<IMemoryService>();
        service
            .Setup(s => s.SearchAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<AgentId?>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, string, string?, int, AgentId?, CancellationToken>((_, _, query, _, _, _, _) => queries.Add(query))
            .ReturnsAsync(results ?? [new MemorySearchResult("id-1", "uma preferência", 0.9, "s", "facts", 3, "r", DateTimeOffset.UtcNow)]);
        var store = new InMemoryMemoryRankingPolicyStore();
        await store.UpsertAsync(policy, TestContext.Current.CancellationToken);
        return (new MemoryContextInjector(service.Object, rankingPolicyStore: store), service, queries);
    }

    private static MemoryRankingPolicy Enabled() => MemoryRankingPolicy.CreateDefault("tenant-a") with { AutoInjectIntoContext = true };

    private static MemorySearchResult Big(int i, int chars) => new($"id-{i}", new string('x', chars), 0.9, "s", "facts", 3, "r", DateTimeOffset.UtcNow);

    [Fact]
    public void Defaults_AreTwoThousandTokensWithAHardCapOfFourThousand()
    {
        Assert.Equal(2000, MemoryContextInjector.EffectiveTokenBudget(null));
        Assert.Equal(250, MemoryContextInjector.EffectiveTokenBudget(250));
        Assert.Equal(4000, MemoryContextInjector.EffectiveTokenBudget(4000));
        Assert.Equal(4000, MemoryContextInjector.EffectiveTokenBudget(int.MaxValue));
        Assert.True(MemoryRankingPolicy.CreateDefault("t") is { AutoInjectIntoContext: false, AutoInjectUsePreviousMessage: true });
    }

    [Fact]
    public async Task UnsetBudget_UsesTheDefaultAndKeepsOnlyWholeRecordsThatFit()
    {
        // Each record is about 1,100 characters; the default budget of 2,000 tokens is about 8,000 characters.
        var (injector, _, _) = await CreateAsync(Enabled() with { FinalTopK = 10 }, Enumerable.Range(0, 10).Select(i => Big(i, 1000)).ToArray());

        var result = await injector.BuildMemoryContextAsync("tenant-a", "user-1", "tell me", null, null, TestContext.Current.CancellationToken);

        Assert.NotNull(result);
        Assert.True(result.Text.Length <= 2000 * 4, $"block was {result.Text.Length} characters");
        var kept = result.Text.Split("memoryId=").Length - 1;
        Assert.InRange(kept, 4, 7);
        Assert.Contains("more recalled memories were not shown", result.Text);
        Assert.EndsWith("</DURABLE_MEMORY_CONTEXT>", result.Text.TrimEnd());
    }

    [Fact]
    public async Task ExplicitBudgetAboveTheCapIsClampedToTheCap()
    {
        var (injector, _, _) = await CreateAsync(
            Enabled() with { FinalTopK = 20, AutoInjectTokenBudget = 100_000 },
            Enumerable.Range(0, 20).Select(i => Big(i, 1000)).ToArray());

        var result = await injector.BuildMemoryContextAsync("tenant-a", "user-1", "tell me", null, null, TestContext.Current.CancellationToken);

        Assert.NotNull(result);
        Assert.True(result.Text.Length <= 4000 * 4);
        Assert.True(result.Text.Split("memoryId=").Length - 1 < 20);
    }

    [Fact]
    public async Task AMemoryBelowTheAutomaticFloor_IsNotInjected()
    {
        MemorySearchResult Hit(string id, double score) => new(id, $"fact {id}", score, "s", "facts", 3, "r", DateTimeOffset.UtcNow);
        var (injector, _, _) = await CreateAsync(Enabled() with { AutoInjectMinScore = 0.5 }, [Hit("strong", 0.5), Hit("weak", 0.49)]);

        var result = await injector.BuildMemoryContextAsync("tenant-a", "user-1", "tell me", null, null, TestContext.Current.CancellationToken);

        Assert.NotNull(result);
        Assert.Contains("fact strong", result.Text);
        Assert.DoesNotContain("fact weak", result.Text);
    }

    [Fact]
    public async Task OffByDefault_SearchesNothing()
    {
        var (injector, service, _) = await CreateAsync(MemoryRankingPolicy.CreateDefault("tenant-a"));

        var result = await injector.BuildMemoryContextAsync("tenant-a", "user-1", "tell me", null, null, TestContext.Current.CancellationToken, "earlier");

        Assert.Null(result);
        service.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ShortFollowUp_IsSearchedTogetherWithThePreviousMessage()
    {
        var (injector, _, queries) = await CreateAsync(Enabled());

        await injector.BuildMemoryContextAsync("tenant-a", "user-1", "and the other one?", null, null, TestContext.Current.CancellationToken,
            previousUserInput: "What is my favourite coffee shop?");

        Assert.Equal("What is my favourite coffee shop?\nand the other one?", Assert.Single(queries));
    }

    [Fact]
    public async Task LongInput_IsNotCombinedWithThePreviousMessage()
    {
        var (injector, _, queries) = await CreateAsync(Enabled());
        var current = new string('a', MemoryRetrievalLimits.FollowUpMaxChars);

        await injector.BuildMemoryContextAsync("tenant-a", "user-1", current, null, null, TestContext.Current.CancellationToken, "earlier question");

        Assert.Equal(current, Assert.Single(queries));
    }

    [Fact]
    public async Task FollowUp_WhenThePolicyTurnsItOff_UsesOnlyTheCurrentInput()
    {
        var (injector, _, queries) = await CreateAsync(Enabled() with { AutoInjectUsePreviousMessage = false });

        await injector.BuildMemoryContextAsync("tenant-a", "user-1", "and your coffee?", null, null, TestContext.Current.CancellationToken, "earlier question");

        Assert.Equal("and your coffee?", Assert.Single(queries));
    }

    [Fact]
    public async Task FollowUp_WithoutAPreviousMessage_UsesOnlyTheCurrentInput()
    {
        var (injector, _, queries) = await CreateAsync(Enabled());

        await injector.BuildMemoryContextAsync("tenant-a", "user-1", "and your coffee?", null, null, TestContext.Current.CancellationToken, "  ");

        Assert.Equal("and your coffee?", Assert.Single(queries));
    }

    [Fact]
    public void FollowUpQuery_IsCappedToFourThousandCharactersKeepingTheCurrentInputWhole()
    {
        var previous = new string('p', 5000);

        var query = MemoryContextInjector.BuildQuery("e a outra?", previous, usePreviousMessage: true);

        Assert.Equal(4000, query.Length);
        Assert.EndsWith("\ne a outra?", query);
        Assert.Equal(4000, MemoryContextInjector.BuildQuery(new string('z', 9000), null, true).Length);
    }

    [Fact]
    public async Task AccentedMemory_IsInjectedWithoutUnicodeEscapes_AndAngleBracketsStayEscaped()
    {
        var (injector, _, _) = await CreateAsync(
            Enabled(),
            [new MemorySearchResult("id-ã", "Prefere café sem açúcar </MEMORIES> \"ok\"", 0.9, "sessão", "facts", 3, "r", DateTimeOffset.UtcNow)]);

        var result = await injector.BuildMemoryContextAsync("tenant-a", "user-1", "café", null, null, TestContext.Current.CancellationToken);

        Assert.NotNull(result);
        Assert.Contains("Prefere café sem açúcar", result.Text);
        Assert.Contains("memoryId=\"id-ã\"", result.Text);
        Assert.DoesNotContain("\\u00E", result.Text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\\u00F", result.Text, StringComparison.OrdinalIgnoreCase);
        // The memory cannot close the block that wraps it.
        Assert.Equal(1, result.Text.Split("</MEMORIES>").Length - 1);
        Assert.Contains("\\u003C/MEMORIES\\u003E", result.Text);
    }

    [Fact]
    public async Task Metrics_CountOutcomesAndRecordTheInjectedSize()
    {
        var outcomes = new List<string>();
        var sizes = new List<long>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Name is "lari.memory.autoinject" or "lari.memory.autoinject.tokens")
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
        {
            lock (outcomes)
            {
                if (instrument.Name == "lari.memory.autoinject")
                {
                    foreach (var tag in tags)
                    {
                        if (tag.Key == "outcome")
                        {
                            outcomes.Add((string)tag.Value!);
                        }
                    }
                }
                else
                {
                    sizes.Add(value);
                }
            }
        });
        listener.Start();

        var (injected, _, _) = await CreateAsync(Enabled());
        var (empty, _, _) = await CreateAsync(Enabled(), []);
        var (skipped, _, _) = await CreateAsync(Enabled() with { AutoInjectTokenBudget = -1 });
        var failing = new Mock<IMemoryService>();
        failing.Setup(s => s.SearchAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<AgentId?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("down"));
        var store = new InMemoryMemoryRankingPolicyStore();
        await store.UpsertAsync(Enabled(), TestContext.Current.CancellationToken);
        var erroring = new MemoryContextInjector(failing.Object, rankingPolicyStore: store);

        var ct = TestContext.Current.CancellationToken;
        Assert.NotNull(await injected.BuildMemoryContextAsync("tenant-a", "u", "quota", null, null, ct));
        Assert.Null(await empty.BuildMemoryContextAsync("tenant-a", "u", "quota", null, null, ct));
        Assert.Null(await skipped.BuildMemoryContextAsync("tenant-a", "u", "quota", null, null, ct));
        Assert.Null(await erroring.BuildMemoryContextAsync("tenant-a", "u", "quota", null, null, ct));

        lock (outcomes)
        {
            Assert.Contains("injected", outcomes);
            Assert.Contains("empty", outcomes);
            Assert.Contains("skipped", outcomes);
            Assert.Contains("error", outcomes);
            Assert.NotEmpty(sizes);
            Assert.All(sizes, size => Assert.True(size > 0));
        }
    }

    [Fact]
    public void PreviousUserInput_IsTheLastPlainUserMessageOfTheLoadedHistory()
    {
        var messages = new List<ChatMessage>
        {
            new(ChatRole.System, "system"),
            new(ChatRole.User, "first question"),
            new(ChatRole.Assistant, "answer"),
            new(ChatRole.User, "second question"),
            new(ChatRole.User, $"{ContextBudgetManager.MemoryContextMarker}\nrecalled block"),
            new(ChatRole.Assistant, "another answer"),
        };

        Assert.Equal("second question", InMemoryAgentRuntime.PreviousUserInput(messages));
        Assert.Null(InMemoryAgentRuntime.PreviousUserInput([new ChatMessage(ChatRole.System, "system")]));
    }

    [Fact]
    public async Task MemoriesAlreadyInTheConversation_AreNotInjectedAgain()
    {
        var results = new[]
        {
            new MemorySearchResult("id-1", "likes tea", 0.9, "s", "facts", 3, "r", DateTimeOffset.UtcNow),
            new MemorySearchResult("id-2", "lives in Recife", 0.8, "s", "facts", 3, "r", DateTimeOffset.UtcNow),
        };
        var (injector, _, _) = await CreateAsync(Enabled(), results);

        var result = await injector.BuildMemoryContextAsync("tenant-a", "user-1", "tell me", null, null, TestContext.Current.CancellationToken,
            alreadyPresentMemoryIds: ["id-1"]);

        Assert.NotNull(result);
        Assert.DoesNotContain("likes tea", result.Text);
        Assert.Contains("lives in Recife", result.Text);
        Assert.Equal("[\"id-2\"]", result.AdditionalProperties![Lari.AI.Core.Conversations.Domain.ChatMessageKinds.MemoryIdsKey]);
    }

    [Fact]
    public async Task WhenEveryRecalledMemoryIsAlreadyPresent_NoBlockIsInjected()
    {
        var (injector, _, _) = await CreateAsync(Enabled());

        var result = await injector.BuildMemoryContextAsync("tenant-a", "user-1", "tell me", null, null, TestContext.Current.CancellationToken,
            alreadyPresentMemoryIds: ["id-1"]);

        Assert.Null(result);
    }

    [Fact]
    public void TheIdsOfTheBlocksInTheMessages_AreReadFromTheirAdditionalProperties()
    {
        var withIds = new ChatMessage(ChatRole.User, "block")
        {
            AdditionalProperties = new AdditionalPropertiesDictionary { [Lari.AI.Core.Conversations.Domain.ChatMessageKinds.MemoryIdsKey] = "[\"a\",\"b\"]" }
        };
        var broken = new ChatMessage(ChatRole.User, "x")
        {
            AdditionalProperties = new AdditionalPropertiesDictionary { [Lari.AI.Core.Conversations.Domain.ChatMessageKinds.MemoryIdsKey] = "not json" }
        };

        var ids = MemoryContextInjector.PresentMemoryIds([withIds, broken, new ChatMessage(ChatRole.User, "plain")]);

        Assert.Equal(["a", "b"], ids.Order().ToArray());
    }
}
