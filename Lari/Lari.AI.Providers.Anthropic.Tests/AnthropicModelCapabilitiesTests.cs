using System.Net;
using System.Text;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Providers.Anthropic.Chat;
using Lari.AI.Providers.Anthropic.Configuration;
using Lari.AI.Providers.Anthropic.Models;
using Lari.AI.Testing.Http;
using Xunit;

namespace Lari.AI.Providers.Anthropic.Tests;

public sealed class AnthropicModelCapabilitiesTests
{
    // Shape documented at https://platform.claude.com/docs/en/api/models/list (item fields id, display_name,
    // created_at, max_input_tokens, max_tokens, capabilities.*, lifecycle, deprecated_at, retires_at).
    // Replaced by a recorded response after the first live run.
    private const string Page = """
        {"data":[
          {"type":"model","id":"claude-sonnet-5-5","display_name":"Claude Sonnet 5.5","created_at":"2026-09-01T00:00:00Z",
           "max_input_tokens":1000000,"max_tokens":64000,"lifecycle":"active",
           "capabilities":{"image_input":{"supported":true},"pdf_input":{"supported":true},"structured_outputs":{"supported":true},
             "thinking":{"supported":true,"types":{"adaptive":{"supported":true},"enabled":{"supported":false},"disabled":{"supported":false},"between_tools":{"supported":false}}},
             "effort":{"supported":true,"low":{"supported":true},"medium":{"supported":true},"high":{"supported":true},"xhigh":{"supported":false},"max":{"supported":false}}}},
          {"type":"model","id":"claude-haiku-5-5","display_name":"Claude Haiku 5.5","created_at":"2026-09-01T00:00:00Z",
           "max_input_tokens":200000,"max_tokens":64000,"lifecycle":"active",
           "capabilities":{"thinking":{"supported":true,"types":{"adaptive":{"supported":true},"enabled":{"supported":false},"disabled":{"supported":true}}},
             "effort":{"supported":true,"low":{"supported":true},"medium":{"supported":true}}}},
          {"type":"model","id":"claude-old-1","display_name":"Old one","created_at":"2025-01-01T00:00:00Z","max_input_tokens":200000,
           "lifecycle":"deprecated","deprecated_at":"2026-10-01T00:00:00Z","retires_at":"2027-04-01T00:00:00Z"},
          {"type":"model","id":"claude-gone-1","display_name":"Gone","lifecycle":"retired"},
          {"type":"model","id":"claude-future-9","display_name":"Future"}
        ],"has_more":false,"first_id":"claude-sonnet-5-5","last_id":"claude-future-9"}
        """;

    [Fact]
    public async Task MapsCapabilitiesLifecycleAndDerivedParameters()
    {
        using var client = Client(new AnthropicOptions { ApiKey = "k", Model = "claude-haiku-5-5", IncludeDeprecatedModels = true }, new Counting(Page));

        var models = await client.ListModelsAsync(TestContext.Current.CancellationToken);

        Assert.DoesNotContain(models, m => m.Id == "claude-gone-1");
        var sonnet = models.Single(m => m.Id == "claude-sonnet-5-5");
        Assert.Equal(1_000_000, sonnet.ContextLength);
        Assert.Equal("active", sonnet.Lifecycle);
        Assert.True(sonnet.Capabilities!["thinking.adaptive"]);
        Assert.False(sonnet.Capabilities["thinking.disabled"]);
        Assert.True(sonnet.Capabilities["image_input"]);
        Assert.Contains("reasoning", sonnet.SupportedParameters!);
        Assert.Contains("reasoning_effort", sonnet.SupportedParameters!);
        Assert.DoesNotContain("tool_choice", sonnet.SupportedParameters!);
        Assert.DoesNotContain("temperature", sonnet.SupportedParameters!);

        var haiku = models.Single(m => m.Id == "claude-haiku-5-5");
        Assert.Contains("tool_choice", haiku.SupportedParameters!);
        Assert.True(haiku.Capabilities!["thinking.disabled"]);

        // Each accepted effort level is a capability flag; unsupported or undeclared levels are absent.
        Assert.Equal(["effort.high", "effort.low", "effort.medium"], sonnet.Capabilities.Keys.Where(k => k.StartsWith("effort.", StringComparison.Ordinal)).Order());
        Assert.Equal(["effort.low", "effort.medium"], haiku.Capabilities.Keys.Where(k => k.StartsWith("effort.", StringComparison.Ordinal)).Order());

        var old = models.Single(m => m.Id == "claude-old-1");
        Assert.Equal("deprecated", old.Lifecycle);
        Assert.Equal(new DateTimeOffset(2026, 10, 1, 0, 0, 0, TimeSpan.Zero), old.DeprecatedAt);
        Assert.Equal(new DateTimeOffset(2027, 4, 1, 0, 0, 0, TimeSpan.Zero), old.RetiresAt);
    }

    [Fact]
    public async Task UnknownModelHasNoReasoningOrToolChoiceFlagsButNeverFails()
    {
        using var client = Client(new AnthropicOptions { ApiKey = "k", Model = "claude-future-9" }, new Counting(Page));

        var future = (await client.ListModelsAsync(TestContext.Current.CancellationToken)).Single(m => m.Id == "claude-future-9");

        Assert.Empty(future.Capabilities!);
        Assert.DoesNotContain("reasoning", future.SupportedParameters!);
        Assert.Contains("tool_choice", future.SupportedParameters!);
        var caps = AnthropicModelRules.For("some-unknown-model");
        Assert.Null(caps.ForcedToolChoice);
        Assert.Null(caps.ThinkingEnabled);
        Assert.Empty(caps.EffortLevels);
    }

    [Theory]
    [InlineData("claude-fable-5-2", false, false)]
    [InlineData("claude-mythos-5-1", false, false)]
    [InlineData("claude-opus-5-5", false, false)]
    [InlineData("claude-sonnet-5-5", false, false)]
    [InlineData("claude-fable-5-1", false, false)]
    [InlineData("claude-haiku-5-5", null, false)]
    [InlineData("claude-opus-5", null, false)]
    [InlineData("claude-sonnet-5", null, false)]
    [InlineData("claude-opus-4-7", null, false)]
    [InlineData("claude-opus-4-8", null, false)]
    [InlineData("claude-opus-4-6", null, null)]
    [InlineData("claude-sonnet-4-5-20250929", null, null)]
    public void RuleTableCoversTheDocumentedIds(string id, bool? forcedTools, bool? manualThinking)
    {
        var caps = AnthropicModelRules.For(id);

        Assert.Equal(forcedTools, caps.ForcedToolChoice);
        Assert.Equal(manualThinking, caps.ThinkingEnabled);
    }

    [Fact]
    public async Task ApiValueWinsOverTheRuleTable()
    {
        const string page = """{"data":[{"id":"claude-opus-5-5","capabilities":{"thinking":{"types":{"enabled":{"supported":true}}}}}],"has_more":false}""";
        using var client = Client(new AnthropicOptions { ApiKey = "k", Model = "m" }, new Counting(page));

        var model = (await client.ListModelsAsync(TestContext.Current.CancellationToken)).Single();

        Assert.True(model.Capabilities!["thinking.enabled"]);
        Assert.False(model.Capabilities["forced_tool_choice"]);
    }

    [Fact]
    public async Task HidesDeprecatedModelsUnlessOptedInOrConfigured()
    {
        using var hidden = Client(new AnthropicOptions { ApiKey = "k", Model = "claude-haiku-5-5" }, new Counting(Page));
        using var configured = Client(new AnthropicOptions { ApiKey = "k", Model = "claude-old-1" }, new Counting(Page));

        Assert.DoesNotContain(await hidden.ListModelsAsync(TestContext.Current.CancellationToken), m => m.Id == "claude-old-1");
        Assert.Contains(await configured.ListModelsAsync(TestContext.Current.CancellationToken), m => m.Id == "claude-old-1");
    }

    [Fact]
    public async Task CachesPerCredentialWithinTheTtlAndRefreshesAfterIt()
    {
        var time = new ManualTime();
        var cache = new AnthropicModelCatalogCache(time);
        var handler = new Counting(Page);
        var options = new AnthropicOptions { ApiKey = "key-a", Model = "claude-haiku-5-5", ModelCatalogCacheMinutes = 10 };
        using var first = Client(options, handler, cache);
        using var second = Client(options, handler, cache);

        await first.ListModelsAsync(TestContext.Current.CancellationToken);
        await second.ListModelsAsync(TestContext.Current.CancellationToken);
        Assert.Equal(1, handler.Calls);

        using var otherKey = Client(new AnthropicOptions { ApiKey = "key-b", Model = "claude-haiku-5-5" }, handler, cache);
        using var otherWorkspace = Client(new AnthropicOptions { ApiKey = "key-a", Model = "claude-haiku-5-5", WorkspaceId = "ws" }, handler, cache);
        await otherKey.ListModelsAsync(TestContext.Current.CancellationToken);
        await otherWorkspace.ListModelsAsync(TestContext.Current.CancellationToken);
        Assert.Equal(3, handler.Calls);

        time.Advance(TimeSpan.FromMinutes(11));
        await first.ListModelsAsync(TestContext.Current.CancellationToken);
        Assert.Equal(4, handler.Calls);
    }

    [Fact]
    public async Task ZeroMinutesDisablesTheCache()
    {
        var handler = new Counting(Page);
        using var client = Client(new AnthropicOptions { ApiKey = "k", Model = "m", ModelCatalogCacheMinutes = 0 }, handler, new AnthropicModelCatalogCache(new ManualTime()));

        await client.ListModelsAsync(TestContext.Current.CancellationToken);
        await client.ListModelsAsync(TestContext.Current.CancellationToken);

        Assert.Equal(2, handler.Calls);
    }

    [Fact]
    public async Task FailedRefreshServesTheStaleEntryAndIsNotRetriedForAMinute()
    {
        var time = new ManualTime();
        var cache = new AnthropicModelCatalogCache(time);
        var handler = new Counting(Page);
        using var client = Client(new AnthropicOptions { ApiKey = "k", Model = "claude-haiku-5-5", ModelCatalogCacheMinutes = 10 }, handler, cache);
        await client.ListModelsAsync(TestContext.Current.CancellationToken);

        time.Advance(TimeSpan.FromMinutes(11));
        handler.Status = HttpStatusCode.Unauthorized;
        var stale = await client.ListModelsAsync(TestContext.Current.CancellationToken);
        Assert.NotEmpty(stale);
        Assert.Equal(2, handler.Calls);

        await client.ListModelsAsync(TestContext.Current.CancellationToken);
        Assert.Equal(2, handler.Calls);

        time.Advance(TimeSpan.FromMinutes(25));
        handler.Status = HttpStatusCode.OK;
        await client.ListModelsAsync(TestContext.Current.CancellationToken);
        Assert.Equal(3, handler.Calls);
    }

    [Fact]
    public async Task FailureWithoutAStaleEntryIsSurfacedAndRememberedForAMinute()
    {
        var time = new ManualTime();
        var cache = new AnthropicModelCatalogCache(time);
        var handler = new Counting(Page) { Status = HttpStatusCode.Unauthorized };
        using var client = Client(new AnthropicOptions { ApiKey = "k", Model = "m" }, handler, cache);

        var first = await Assert.ThrowsAsync<LariException>(() => client.ListModelsAsync(TestContext.Current.CancellationToken));
        var second = await Assert.ThrowsAsync<LariException>(() => client.ListModelsAsync(TestContext.Current.CancellationToken));

        Assert.Equal(LariErrorCategory.Unauthorized, first.Category);
        Assert.Equal(LariErrorCategory.Unauthorized, second.Category);
        Assert.Equal(1, handler.Calls);
        time.Advance(TimeSpan.FromMinutes(2));
        await Assert.ThrowsAsync<LariException>(() => client.ListModelsAsync(TestContext.Current.CancellationToken));
        Assert.Equal(2, handler.Calls);
    }

    [Fact]
    public void CacheKeyNeverContainsTheApiKey()
    {
        var key = AnthropicModelCatalogCache.KeyFor("https://api.anthropic.com", "ws", "sk-ant-secret-value");

        Assert.DoesNotContain("secret", key, StringComparison.OrdinalIgnoreCase);
        Assert.NotEqual(key, AnthropicModelCatalogCache.KeyFor("https://api.anthropic.com", "ws", "sk-ant-other"));
        Assert.Equal(64, key.Length);
    }

    [Fact]
    public async Task RequestShapingLooksUpCachedCapabilitiesThenTheRuleTableWithoutListing()
    {
        var cache = new AnthropicModelCatalogCache(new ManualTime());
        var handler = new Counting(Page);
        using var client = Client(new AnthropicOptions { ApiKey = "k", Model = "claude-haiku-5-5" }, handler, cache);

        Assert.False(client.GetCapabilities("claude-sonnet-5-5").ForcedToolChoice ?? true);
        Assert.Equal(0, handler.Calls);
        await client.ListModelsAsync(TestContext.Current.CancellationToken);
        Assert.True(client.GetCapabilities("claude-haiku-5-5").ThinkingDisabled);
        Assert.Null(client.GetCapabilities("claude-unknown").ThinkingDisabled);
    }

    private static AnthropicChatClient Client(AnthropicOptions options, HttpMessageHandler handler, AnthropicModelCatalogCache? cache = null)
        => new(options, new HttpClient(handler), ownsClient: true, cache);

    private sealed class ManualTime : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 11, 23, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }

    private sealed class Counting(string body) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            var content = Status == HttpStatusCode.OK ? body : FixtureFile.ReadText("error.401.json");
            return Task.FromResult(new HttpResponseMessage(Status) { Content = new StringContent(content, Encoding.UTF8, "application/json") });
        }
    }
}
