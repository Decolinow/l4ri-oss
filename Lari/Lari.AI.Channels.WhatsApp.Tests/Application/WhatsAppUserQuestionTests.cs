using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Lari.AI.Channels.WhatsApp.Application;
using Lari.AI.Channels.WhatsApp.Infrastructure;
using Lari.AI.Channels.WhatsApp.Tests.Infrastructure;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Identity.Authorization;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Conversations.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Lari.AI.Runtime.Tools.BuiltIn;
using Lari.AI.Runtime.Tools.Infrastructure.InMemory;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Channels.WhatsApp.Tests.Application;

/// <summary><c>ask_user_question</c> over WhatsApp: the real runtime, a scripted model and a fake Graph API.</summary>
public sealed class WhatsAppUserQuestionTests
{
    private const string Contact = "15551234567";

    [Fact]
    public async Task TheQuestionIsSentNumbered_AndANumberFromTheContactResumesTheRun()
    {
        var bot = await Bot.CreateAsync();

        var asked = Assert.Single(await bot.ReceiveAsync(Contact, "Make a video"));
        Assert.Contains("Which format?", asked);
        Assert.Contains("1) Tall - Reels", asked);
        Assert.Contains("```\n|9:16|\n```", asked);
        Assert.Contains("2) Wide", asked);
        Assert.True(Assert.Single(await bot.WaitingAsync()).AllowsUserQuestions);

        Assert.Equal("Done.", Assert.Single(await bot.ReceiveAsync(Contact, "2")));

        Assert.Contains("\"selected\":[\"Wide\"]", bot.Model.LastToolResult);
        Assert.Empty(await bot.WaitingAsync());
    }

    [Theory]
    [InlineData("1, 2", "\"selected\":[\"Tall\",\"Wide\"]")]
    [InlineData("a square one", "\"other\":\"a square one\"")]
    public async Task SeveralNumbersAndFreeText_AreAnswers(string reply, string recorded)
    {
        var bot = await Bot.CreateAsync(multiSelect: true);
        await bot.ReceiveAsync(Contact, "Make a video");

        await bot.ReceiveAsync(Contact, reply);

        Assert.Contains(recorded, bot.Model.LastToolResult);
    }

    [Fact]
    public async Task AMessageThatDoesNotAnswer_CancelsTheQuestion_AndStartsItsOwnRun()
    {
        var bot = await Bot.CreateAsync();
        await bot.ReceiveAsync(Contact, "Make a video");
        var first = Assert.Single(await bot.WaitingAsync());

        await bot.ReceiveAsync(Contact, "9");

        Assert.Equal(AgentRunState.Cancelled, (await bot.Runs.GetAsync(first.Id, "tenant-1", TestContext.Current.CancellationToken))!.State);
        Assert.Equal("9", bot.Model.LastUserText);
    }

    [Theory]
    [InlineData("15550000000", "1234")]
    [InlineData(Contact, "9999")]
    public async Task NobodyElseAnswers_NeitherAnotherContactNorAnotherTenant(string from, string phoneNumberId)
    {
        var bot = await Bot.CreateAsync();
        await bot.ReceiveAsync(Contact, "Make a video");
        var first = Assert.Single(await bot.WaitingAsync());

        // The second number belongs to another tenant.
        await bot.ReceiveAsync(from, "1", phoneNumberId, phoneNumberId == "9999" ? "tenant-2" : null);

        var run = (await bot.Runs.GetAsync(first.Id, "tenant-1", TestContext.Current.CancellationToken))!;
        Assert.Equal(AgentRunState.WaitingForInput, run.State);
        Assert.Null(run.ToolCallCheckpoint!.UserQuestion!.Response);
    }

    [Fact]
    public async Task SwitchedOff_TheAgentIsNotOfferedTheTool()
    {
        var bot = await Bot.CreateAsync(enabled: false);

        await bot.ReceiveAsync(Contact, "Make a video");

        Assert.DoesNotContain(UserQuestionTool.Name, bot.Model.OfferedTools);
        Assert.Empty(await bot.WaitingAsync());
    }

    private sealed class Bot
    {
        private readonly InMemoryWhatsAppWebhookInbox _inbox = new(TimeProvider.System);
        private readonly InMemoryChannelOutboxStore _outbox = new();
        private readonly HashSet<Guid> _sent = [];
        private readonly FakeGraph _graph = new();
        private WhatsAppInboxWorker _worker = null!;
        private WhatsAppChannelOutboundSender _sender = null!;
        private Lari.AI.Channels.WhatsApp.Configuration.WhatsAppOptions _options = null!;
        private long _timestamp = 1720000000;
        private int _messages;

        public InMemoryRunStore Runs { get; } = new();
        public ScriptedModel Model { get; private set; } = null!;

        public static async Task<Bot> CreateAsync(bool enabled = true, bool multiSelect = false)
        {
            var agent = AgentDefinitions.CreateDefault("Router", "Answers.", "You help.") with
            {
                Tools = new List<ToolDescriptor> { UserQuestionTool.Descriptor }
            };
            var bot = new Bot { Model = new ScriptedModel(multiSelect) };
            bot._options = TestFixtures.Options(agent.Id.Value);
            bot._options.UserQuestionsEnabled = enabled;
            bot._options.PhoneNumberId = "1234";
            bot._options.AccessToken = "test-token";
            var options = TestFixtures.OptionsWrapper(bot._options);
            var client = new WhatsAppCloudApiClient(
                new HttpClient(bot._graph) { BaseAddress = new Uri("https://graph.facebook.com/") }, options);
            bot._sender = new WhatsAppChannelOutboundSender(client);

            var tools = new InMemoryToolRegistry();
            await tools.RegisterAsync(new UserQuestionTools());
            var chat = new InMemoryChatStore();
            var runtime = new InMemoryAgentRuntime(
                agentRegistry: new InMemoryAgentRegistry([agent]),
                chatClientProvider: new DefaultChatClientProvider(bot.Model),
                toolRegistry: tools,
                runStore: bot.Runs,
                sessionStore: chat,
                messageStore: chat,
                authorizationService: new AllowAll());
            bot._worker = new WhatsAppInboxWorker(
                bot._inbox,
                new WhatsAppInboundNormalizer(),
                new InMemoryWhatsAppProcessedEventStore(),
                new InMemoryChannelConversationResolver(options),
                new InMemoryHumanHandoffService(),
                bot._outbox,
                new WhatsAppStatusProcessor(bot._outbox),
                runtime,
                new WhatsAppMediaDownloader(client, new FakeStorageUsageResolver(new InMemoryObjectStorage()), options),
                options,
                TimeProvider.System,
                runStore: bot.Runs);
            return bot;
        }

        public async Task<IReadOnlyList<AgentRun>> WaitingAsync()
            => await Runs.ListByStateAsync("tenant-1", AgentRunState.WaitingForInput, Contact, 10, 0, TestContext.Current.CancellationToken);

        /// <summary>One inbound message through the worker; returns the texts the fake Graph API received for it.</summary>
        public async Task<IReadOnlyList<string>> ReceiveAsync(string from, string text, string phoneNumberId = "1234", string? tenantId = null)
        {
            var ct = TestContext.Current.CancellationToken;
            var ownTenant = _options.TenantId;
            _options.TenantId = tenantId ?? ownTenant;
            var payload = JsonSerializer.Serialize(new
            {
                @object = "whatsapp_business_account",
                entry = new[] { new { id = "WABA", changes = new[] { new { field = "messages", value = new
                {
                    metadata = new { phone_number_id = phoneNumberId },
                    messages = new[] { new { from, id = $"wamid.{++_messages}", timestamp = (++_timestamp).ToString(), type = "text", text = new { body = text } } }
                } } } } }
            });
            await _inbox.StoreAsync(Encoding.UTF8.GetBytes(payload), "sha256=test", DateTimeOffset.UtcNow, ct);
            Assert.Equal(1, await _worker.ProcessInboxAsync(10, ct));
            _options.TenantId = ownTenant;

            var before = _graph.Texts.Count;
            foreach (var entry in _outbox.All.Where(entry => _sent.Add(entry.Id)))
            {
                await _sender.SendAsync(entry.Message, ct);
            }

            return _graph.Texts.Skip(before).ToArray();
        }
    }

    private sealed class FakeGraph : HttpMessageHandler
    {
        public List<string> Texts { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            Texts.Add(body.RootElement.GetProperty("text").GetProperty("body").GetString()!);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"messages":[{"id":"wamid.out"}]}""", Encoding.UTF8, "application/json")
            };
        }
    }

    private sealed class AllowAll : ILariAuthorizationService
    {
        public ValueTask<bool> IsAuthorizedAsync(string action, AgentDefinition agent, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(true);

        public ValueTask<ToolAuthorizationDecision> AuthorizeToolAsync(
            ToolDescriptor tool, ToolInvocationContext context, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(ToolAuthorizationDecision.Allowed());
    }

    /// <summary>Asks once when the tool is offered and the message asks for a video; otherwise says it is done.</summary>
    private sealed class ScriptedModel(bool multiSelect) : IChatClient
    {
        public string LastToolResult { get; private set; } = string.Empty;
        public string LastUserText { get; private set; } = string.Empty;
        public HashSet<string> OfferedTools { get; } = [];

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            var history = messages.ToList();
            OfferedTools.UnionWith(options?.Tools?.Select(tool => tool.Name) ?? []);
            LastUserText = history.Last(message => message.Role == ChatRole.User).Text;
            var last = history[^1];
            var result = last.Contents.OfType<FunctionResultContent>().LastOrDefault();
            if (result is not null)
            {
                LastToolResult = result.Result?.ToString() ?? string.Empty;
            }

            if (result is null && LastUserText == "Make a video" && OfferedTools.Contains(UserQuestionTool.Name))
            {
                var arguments = JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(new
                {
                    questions = new[] { new
                    {
                        header = "Format",
                        question = "Which format?",
                        multiSelect,
                        options = new object[] { new { label = "Tall", description = "Reels", preview = "|9:16|" }, new { label = "Wide" } }
                    } }
                }))!;
                yield return new ChatResponseUpdate(ChatRole.Assistant, [new FunctionCallContent("call-1", UserQuestionTool.Name, arguments)]);
            }
            else
            {
                yield return new ChatResponseUpdate(ChatRole.Assistant, "Done.");
            }
        }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => GetStreamingResponseAsync(messages, options, cancellationToken).ToChatResponseAsync(cancellationToken);

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
