using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Core.Providers.Domain;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.UserMedia.Domain;
using Lari.AI.Core.UserMedia.Ports;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Conversations.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

/// <summary>An attached image reaches a model that can view it, and is explained to one that cannot.</summary>
public sealed class AgentRuntimeImageInputTests
{
    private const string Tenant = "tenant-1";

    [Fact]
    public async Task AnAttachedImageIsSentToAVisionModelAndAgainOnTheNextTurn()
    {
        var test = await Setup.CreateAsync(imageInput: true);

        await test.RunAsync("what is in the picture?", "img-1");

        var images = test.Images(0);
        Assert.Equal("image/png", Assert.Single(images).MediaType);
        Assert.Equal([1, 2, 3], images[0].Data.ToArray());
        Assert.Equal((Tenant, "user-1", "img-1"), Assert.Single(test.Reader.Reads));

        await test.RunAsync("and its colour?");

        Assert.Single(test.Images(1));
        // Only the reference is stored; the bytes are read again for each request.
        var stored = await test.HistoryAsync();
        Assert.DoesNotContain(stored, message => message.AIContents.OfType<DataContent>().Any());
    }

    [Theory]
    [InlineData(false, "cannot view images")]
    [InlineData(null, "not known whether")]
    public async Task AModelThatCannotViewImagesIsToldSoAndGetsNoBytes(bool? imageInput, string expected)
    {
        var test = await Setup.CreateAsync(imageInput);

        await test.RunAsync("what is in the picture?", "img-1");

        Assert.Empty(test.Images(0));
        Assert.Contains(test.Model.Requests[0], message => message.Text.Contains(expected, StringComparison.Ordinal));
        Assert.Empty(test.Reader.Reads);
    }

    [Fact]
    public async Task AProfileSettingDecidesForAModelTheListSaysNothingAbout()
    {
        var test = await Setup.CreateAsync(imageInput: null, new RuntimeContextOptions
        {
            ModelProfiles = new Dictionary<string, RuntimeModelContextOptions> { ["fake-model"] = new() { SupportsImages = true } }
        });

        await test.RunAsync("look", "img-1");

        Assert.Single(test.Images(0));
    }

    [Fact]
    public async Task OnlyTheNewestImagesAreSent()
    {
        var test = await Setup.CreateAsync(imageInput: true, new RuntimeContextOptions { MaxImagesPerRequest = 1 });

        await test.RunAsync("first", "img-1");
        await test.RunAsync("second", "img-2");

        Assert.Equal([2], Assert.Single(test.Images(1)).Data.ToArray().Take(1).Select(value => (int)value));
        Assert.Contains(test.Model.Requests[1], message => message.Text.Contains("Image 1 of 1 (MediaId img-1) is not sent", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("gone", "no longer available")]
    [InlineData("huge", "larger than")]
    public async Task AnImageThatCannotBeReadIsNamed(string mediaId, string expected)
    {
        var test = await Setup.CreateAsync(imageInput: true);

        await test.RunAsync("look", mediaId);

        Assert.Empty(test.Images(0));
        Assert.Contains(test.Model.Requests[0], message => message.Text.Contains(expected, StringComparison.Ordinal));
    }

    private sealed record Setup(
        InMemoryAgentRuntime Runtime, AgentDefinition Agent, InMemoryChatStore Store, Guid Session, VisionModel Model, FakeReader Reader)
    {
        public static async Task<Setup> CreateAsync(bool? imageInput, RuntimeContextOptions? options = null)
        {
            var agent = AgentDefinitions.CreateDefault("Viewer", "Looks.", "You look.");
            var registry = new InMemoryAgentRegistry();
            registry.Register(agent);
            var store = new InMemoryChatStore();
            var session = Guid.NewGuid();
            await store.UpsertAsync(
                new ChatSession(session, agent.Id.Value.ToString(), DateTimeOffset.UtcNow) { TenantId = Tenant },
                TestContext.Current.CancellationToken);
            var model = new VisionModel(imageInput);
            var reader = new FakeReader();
            var runtime = new InMemoryAgentRuntime(
                agentRegistry: registry,
                chatClientProvider: new DefaultChatClientProvider(model),
                messageStore: store,
                runStore: new InMemoryRunStore(),
                contextOptions: options ?? new RuntimeContextOptions(),
                userMediaContent: reader);
            return new Setup(runtime, agent, store, session, model, reader);
        }

        public async Task RunAsync(string input, params string[] mediaIds)
        {
            var events = await Runtime.RunAsync(
                    new AgentRunRequest(Agent.Id, input)
                    {
                        TenantId = Tenant,
                        UserId = "user-1",
                        SessionId = Session.ToString(),
                        MediaReferences = mediaIds
                            .Select(id => new MediaReference(id, MediaReference.ImageKind, "image/png", 3, 1, 1, DateTimeOffset.UtcNow.AddDays(1)))
                            .ToArray()
                    },
                    TestContext.Current.CancellationToken)
                .ToListAsync(TestContext.Current.CancellationToken);
            Assert.Contains(events, evt => evt.Type == AgentRunEventType.RunCompleted);
        }

        public List<DataContent> Images(int request)
            => Model.Requests[request].SelectMany(message => message.Contents.OfType<DataContent>()).ToList();

        public async Task<IReadOnlyList<ChatMessageRecord>> HistoryAsync()
            => await Store.GetHistoryAsync(Session, Tenant, 100, TestContext.Current.CancellationToken);
    }

    private sealed class FakeReader : IUserMediaContentReader
    {
        public List<(string Tenant, string Owner, string MediaId)> Reads { get; } = [];

        public Task<UserMediaContent> ReadAsync(
            string tenantId, string ownerUserId, string mediaId, long maxBytes, CancellationToken cancellationToken = default)
        {
            Reads.Add((tenantId, ownerUserId, mediaId));
            return Task.FromResult(mediaId switch
            {
                "gone" => new UserMediaContent(UserMediaContentStatus.Unavailable),
                "huge" => new UserMediaContent(UserMediaContentStatus.TooLarge),
                "img-2" => new UserMediaContent(UserMediaContentStatus.Ok, new byte[] { 2, 3, 4 }, "image/png"),
                _ => new UserMediaContent(UserMediaContentStatus.Ok, new byte[] { 1, 2, 3 }, "image/png")
            });
        }
    }

    private sealed class VisionModel(bool? imageInput) : IChatClient, ILariModelProvider
    {
        public List<List<ChatMessage>> Requests { get; } = [];

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Requests.Add(messages.ToList());
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, "done");
        }

        public Task<IReadOnlyList<LariModelInfo>> ListModelsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<LariModelInfo>>(
            [
                new LariModelInfo("fake-model", "fake-model", ContextLength: 100_000,
                    Capabilities: imageInput is { } flag ? new Dictionary<string, bool> { ["image_input"] = flag } : null)
            ]);

        public object? GetService(Type serviceType, object? serviceKey = null)
            => serviceType == typeof(ChatClientMetadata) ? new ChatClientMetadata("fake", null, "fake-model")
                : serviceType.IsInstanceOfType(this) ? this : null;

        public void Dispose()
        {
        }
    }
}
