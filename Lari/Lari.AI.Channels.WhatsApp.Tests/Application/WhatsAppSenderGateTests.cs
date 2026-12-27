using Lari.AI.Core.Documents.Ports;
using Lari.AI.Core.Documents.Domain;
using Lari.AI.Core.Home.Domain;
using System.Text;
using Lari.AI.Channels.Application;
using Lari.AI.Channels.WhatsApp.Application;
using Lari.AI.Channels.WhatsApp.Configuration;
using Lari.AI.Channels.WhatsApp.Infrastructure;
using Lari.AI.Channels.WhatsApp.Tests.Application.Fakes;
using Lari.AI.Channels.WhatsApp.Tests.Infrastructure;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.ChannelApprovals;
using Lari.AI.Core.ChannelSettings;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Voice.Links;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.ChannelApprovals;
using Lari.AI.Runtime.Identity.Authorization;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Channels.WhatsApp.Tests.Application;

public sealed class WhatsAppSenderGateTests
{
    private const string Number = "5511999994321";

    [Fact]
    public async Task AnUnknownNumber_GetsNoRunAndNoReply_AndIsCounted()
    {
        var harness = new Harness();

        await harness.ReceiveAsync("wamid.1", "oi");

        Assert.Null(harness.Agent.LastRequest);
        Assert.Empty(harness.Outbox.All);
        Assert.Equal(1, await harness.UnknownCountAsync());
    }

    [Fact]
    public async Task TheCodeFromTheNumber_ConfirmsAndReplies_WithoutARun_ThenRunsAsTheUser()
    {
        var harness = new Harness();
        var code = await harness.AuthorizeAsync();

        await harness.ReceiveAsync("wamid.1", code.Message);

        Assert.Null(harness.Agent.LastRequest);
        Assert.Equal(new ChannelLinkOptions().ConfirmedMessage, Assert.Single(harness.Outbox.All).Message.Text);

        await harness.ReceiveAsync("wamid.2", "oi");

        var request = harness.Agent.LastRequest!;
        Assert.Equal(("user-1", "tenant-1", true), (request.UserId, request.TenantId, request.RequireApprovalForChanges));
        // A home action of medium risk is confirmed with a typed "sim" in the chat; high risk still waits for the console.
        Assert.Equal([HomeToolNames.ActLow, HomeToolNames.ActMedium], request.ChangeToolsWithoutApproval);
        var write = new ToolDescriptor("write_file", "writes", []) { RequiredPermissions = [LariPermissions.ToolsFilesWrite] };
        var decision = await new DefaultAuthorizationService().AuthorizeToolAsync(
            write,
            new ToolInvocationContext("call", write.Name, "{}", new AgentRunId(Guid.NewGuid()), request.TenantId)
            {
                PermissionCeiling = request.PermissionCeiling
            },
            TestContext.Current.CancellationToken);
        Assert.False(decision.IsAllowed);
    }

    [Fact]
    public async Task Stop_RevokesAndReplies_ThenTheNumberIsIgnored()
    {
        var harness = new Harness();
        await harness.LinkAsync();

        await harness.ReceiveAsync("wamid.stop", "PARAR");
        await harness.ReceiveAsync("wamid.after", "oi");

        Assert.Null(harness.Agent.LastRequest);
        Assert.Contains(harness.Outbox.All, entry => entry.Message.Text == new ChannelLinkOptions().LeftMessage);
        Assert.Equal(1, await harness.UnknownCountAsync());
    }

    [Fact]
    public async Task OverTheLimit_OneWaitReply_ThenSilence_UntilTheMinutePasses()
    {
        var harness = new Harness(new WhatsAppSenderGateOptions { MessagesPerMinute = 2 });
        await harness.LinkAsync();
        // The outbox lists in no particular order, so the earlier entries are told apart by id.
        var linked = harness.Outbox.All.Select(entry => entry.Id).ToHashSet();
        var before = linked.Count;

        for (var index = 0; index < 4; index++)
        {
            await harness.ReceiveAsync($"wamid.{index}", "oi");
        }

        var sent = harness.Outbox.All.Where(entry => !linked.Contains(entry.Id)).Select(entry => entry.Message.Text).ToArray();
        Assert.Equal(3, sent.Length);
        Assert.Single(sent, new WhatsAppSenderGateOptions().WaitMessage);

        harness.Clock.Advance(TimeSpan.FromMinutes(1));
        await harness.ReceiveAsync("wamid.later", "oi");
        Assert.Equal(before + 4, harness.Outbox.All.Count);
    }

    [Fact]
    public async Task ABrandMessage_ChangesTheBrandOfTheNextRuns_AndTheirSession()
    {
        var harness = new Harness(brands: new Brands());
        await harness.LinkAsync();
        await harness.ReceiveAsync("wamid.1", "oi");
        var session = harness.Agent.LastRequest!.SessionId;

        await harness.ReceiveAsync("wamid.2", "marca aurora");
        Assert.Contains(harness.Outbox.All, entry => entry.Message.Text == "Marca ativa: Aurora.");
        await harness.ReceiveAsync("wamid.3", "oi");

        Assert.Equal("brand-1", harness.Agent.LastRequest!.BrandId);
        Assert.NotEqual(session, harness.Agent.LastRequest.SessionId);
    }

    [Theory]
    [InlineData("Troque para a marca Aurora")]
    [InlineData("mudar para marca aurora.")]
    public async Task AskingToSwitchTheBrandInWords_ChangesItWithoutARun(string text)
    {
        var harness = new Harness(brands: new Brands());
        await harness.LinkAsync();

        await harness.ReceiveAsync("wamid.1", text);

        Assert.Null(harness.Agent.LastRequest);
        Assert.Equal("brand-1", await harness.ActiveBrandAsync());
    }

    [Fact]
    public async Task ABareYesWhileARequestWaitsOnTheScreen_StartsNoRun()
    {
        var runs = new InMemoryRunStore();
        var harness = new Harness(runStore: runs);
        await harness.LinkAsync();
        await harness.ReceiveAsync("wamid.1", "destranque a porta");
        var request = harness.Agent.LastRequest!;
        await runs.CreateAsync(
            new AgentRun(
                new AgentRunId(Guid.CreateVersion7()), request.AgentId, new AgentVersionId(Guid.CreateVersion7()),
                AgentRunState.WaitingForApproval, "destranque a porta", request.TenantId, harness.Clock.GetUtcNow())
            {
                UserId = request.UserId,
                SessionId = request.SessionId
            },
            TestContext.Current.CancellationToken);

        await harness.ReceiveAsync("wamid.2", "sim");

        Assert.Equal("destranque a porta", harness.Agent.LastRequest!.Input);
        Assert.Contains(harness.Outbox.All, entry => entry.Message.Text.StartsWith("Esse pedido espera a decisão", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AConfirmationQuestion_SaysInWritingHowLongTheYesIsValid()
    {
        var harness = new Harness(confirmations: new Waiting());
        await harness.LinkAsync();

        await harness.ReceiveAsync("wamid.1", "ajuste o ar");
        Assert.Contains(harness.Outbox.All, entry => entry.Message.Text.EndsWith(
            "Responda SIM por escrito em até 30 segundos. Se passar do prazo, é só pedir de novo.", StringComparison.Ordinal));

        await harness.ReceiveAsync("wamid.2", "sim");

        Assert.Equal("sim", harness.Agent.LastRequest!.Input);
    }

    [Fact]
    public async Task APublicNumber_AnswersAnyoneAsToday()
    {
        var harness = new Harness(new WhatsAppSenderGateOptions { Audience = WhatsAppAudience.Public });

        await harness.ReceiveAsync("wamid.1", "oi");

        var request = harness.Agent.LastRequest!;
        Assert.Equal(Number, request.UserId);
        Assert.Null(request.PermissionCeiling);
        Assert.False(request.RequireApprovalForChanges);
    }

    [Fact]
    public async Task TheChosenBrand_IsKeptOnTheLink()
    {
        var harness = new Harness(brands: new Brands());
        await harness.LinkAsync();

        await harness.ReceiveAsync("wamid.1", "marca Aurora");

        Assert.Equal("brand-1", await harness.ActiveBrandAsync());
    }

    [Fact]
    public async Task TheAudienceSavedForTheNumber_WinsOverTheHost()
    {
        var harness = new Harness();
        await harness.Settings.TrySaveAsync(
            new WhatsAppTenantSettings { TenantId = "tenant-1", PhoneNumberId = "1234", Audience = "public" },
            TestContext.Current.CancellationToken);

        await harness.ReceiveAsync("wamid.1", "oi");

        Assert.Equal(Number, harness.Agent.LastRequest!.UserId);
        Assert.Equal(0, await harness.UnknownCountAsync());
    }

    [Fact]
    public async Task WithNoAgentChosen_ALinkedNumber_IsAnsweredByTheDefaultAssistant()
    {
        var assistant = DefaultAgentDefinitionFactory.Create();
        var harness = new Harness(noRouter: true, agents: new InMemoryAgentRegistry([assistant]));
        await harness.LinkAsync();

        await harness.ReceiveAsync("wamid.1", "oi");

        Assert.Equal(assistant.Id, harness.Agent.LastRequest!.AgentId);
    }

    [Fact]
    public async Task WithNoAgentChosen_APublicSender_NeverReachesTheDefaultAssistant()
    {
        var harness = new Harness(
            new WhatsAppSenderGateOptions { Audience = WhatsAppAudience.Public },
            noRouter: true, agents: new InMemoryAgentRegistry([DefaultAgentDefinitionFactory.Create()]));

        await harness.ReceiveAsync("wamid.1", "oi");

        Assert.Null(harness.Agent.LastRequest);
        Assert.Single(harness.Outbox.All);
    }

    [Theory]
    [InlineData(true, 4)]
    [InlineData(false, 4)]
    [InlineData(true, 25 * 1024 * 1024 + 1)]
    public async Task TheTextOfADocument_ReachesTheRunOfALinkedNumberOnly(bool linked, int size)
    {
        var options = TestFixtures.OptionsWrapper(TestFixtures.Options(Guid.NewGuid()));
        var client = new WhatsAppCloudApiClient(
            new HttpClient(new FileGraph(size)) { BaseAddress = new Uri("https://graph.facebook.com/") }, options);
        var harness = new Harness(
            new WhatsAppSenderGateOptions { Audience = linked ? WhatsAppAudience.Team : WhatsAppAudience.Public },
            downloader: new WhatsAppMediaDownloader(client, new FakeStorageUsageResolver(new InMemoryObjectStorage()), options),
            documents: new FixedText());
        if (linked) await harness.LinkAsync();

        await harness.ReceiveAsync("wamid.1", """
            "type":"document","document":{"id":"media-1","mime_type":"application/pdf","filename":"nota.pdf","caption":"o que diz?"}
            """, raw: true);

        Assert.Equal(linked && size == 4, harness.Agent.LastRequest!.Input.Contains("total 42", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ADocumentThatWasRead_GoesAsText_WithNoReferenceToOpen_AndANameTheExtractorCanParse()
    {
        var options = TestFixtures.OptionsWrapper(TestFixtures.Options(Guid.NewGuid()));
        var client = new WhatsAppCloudApiClient(
            new HttpClient(new FileGraph(4)) { BaseAddress = new Uri("https://graph.facebook.com/") }, options);
        var extractor = new FixedText();
        var harness = new Harness(
            new WhatsAppSenderGateOptions { Audience = WhatsAppAudience.Team },
            downloader: new WhatsAppMediaDownloader(client, new FakeStorageUsageResolver(new InMemoryObjectStorage()), options),
            documents: extractor);
        await harness.LinkAsync();

        await harness.ReceiveAsync("wamid.1", """
            "type":"document","document":{"id":"media-1","mime_type":"application/pdf","caption":"o que diz?"}
            """, raw: true);

        var input = harness.Agent.LastRequest!.Input;
        Assert.Contains("total 42", input, StringComparison.Ordinal);
        Assert.DoesNotContain("[document", input, StringComparison.Ordinal);
        Assert.DoesNotContain("lari-media:", input, StringComparison.Ordinal);
        Assert.Equal("arquivo.pdf", extractor.FileName);
    }

    [Theory]
    [InlineData("Veja [o calendário](/marketing/calendar).", null, "Veja o calendário (no menu do console).")]
    [InlineData("Veja [o calendário](/marketing/calendar).", "http://localhost:5173", "Veja o calendário (no menu do console).")]
    [InlineData("Veja [o calendário](/marketing/calendar \"Calendário\").", null, "Veja o calendário (no menu do console).")]
    [InlineData("![Arte](/api/media/1)", null, "Arte (no menu do console)")]
    [InlineData("Veja [o calendário](/marketing/calendar).", "https://lari.example.test/", "Veja o calendário: https://lari.example.test/marketing/calendar.")]
    [InlineData("[Guia](https://example.test/a)", null, "Guia: https://example.test/a")]
    [InlineData("Itens [1] (dois)", null, "Itens [1] (dois)")]
    [InlineData("Enviar a [Ana](mailto:outra@example.test)", null, "Enviar a Ana: mailto:outra@example.test")]
    public void ALinkOfAnAnswer_IsWrittenSoAPhoneCanUseIt(string text, string? console, string expected)
        => Assert.Equal(expected, WhatsAppLinks.ForPhone(text, console));

    [Theory]
    [InlineData("[a](/x")]
    [InlineData("[a [b [c]]](/x)")]
    [InlineData("](/x)")]
    public void NoTextKeepsARelativeLink(string text)
    {
        Assert.DoesNotContain("](/", WhatsAppLinks.ForPhone(text), StringComparison.Ordinal);
        Assert.DoesNotContain("](/", WhatsAppLinks.ForPhone(text, "https://lari.example.test"), StringComparison.Ordinal);
    }

    private sealed class FixedText : IDocumentContentExtractor
    {
        public string? FileName { get; private set; }

        public Task<DocumentContent> ExtractAsync(Stream stream, string fileName, string? contentType, CancellationToken cancellationToken = default)
        {
            FileName = fileName;
            return Task.FromResult(new DocumentContent("total 42"));
        }
    }

    private sealed class FileGraph(int size) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            HttpContent content = request.RequestUri!.Host == "lookaside.fbsbx.com"
                ? new ByteArrayContent(new byte[size])
                : new StringContent(
                    """{"url":"https://lookaside.fbsbx.com/media-1","mime_type":"application/pdf","file_size":4,"id":"media-1"}""",
                    Encoding.UTF8, "application/json");
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = content });
        }
    }

    private sealed class Waiting : ISpokenConfirmation
    {
        public ValueTask<bool> ConfirmAsync(string tenantId, string userId, string sessionId, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(true);

        public ValueTask<string?> QuestionAsync(
            string tenantId, string userId, string sessionId, Guid runId, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<string?>("Confirma?");

        public ValueTask WithdrawAsync(string tenantId, string userId, string sessionId, CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;
    }

    private sealed class Brands : IChannelBrandDirectory
    {
        public ValueTask<IReadOnlyList<ChannelBrand>> ListAsync(string tenantId, string userId, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IReadOnlyList<ChannelBrand>>([new ChannelBrand("brand-1", "Aurora")]);
    }

    private sealed class Access : IEffectiveAccessResolver
    {
        public ValueTask<EffectiveAccess?> ResolveAsync(string tenantId, string userId, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<EffectiveAccess?>(new EffectiveAccess(userId, tenantId, "u@example.test", "U", "u", [], [], [], []));
    }

    private sealed class Harness
    {
        private readonly InMemoryWhatsAppWebhookInbox _inbox;
        private readonly InMemoryChannelSenderLinkStore _links = new();
        private readonly ChannelLinkVerificationService _verification;
        private readonly WhatsAppInboxWorker _worker;

        public Harness(
            WhatsAppSenderGateOptions? gateOptions = null, IChannelBrandDirectory? brands = null,
            bool noRouter = false, IAgentRegistry? agents = null,
            WhatsAppMediaDownloader? downloader = null, IDocumentContentExtractor? documents = null,
            InMemoryRunStore? runStore = null, ISpokenConfirmation? confirmations = null)
        {
            var options = TestFixtures.Options(noRouter ? null : Guid.NewGuid());
            _inbox = new InMemoryWhatsAppWebhookInbox(Clock);
            _verification = new ChannelLinkVerificationService(new ChannelLinkOptions(), _links, new Access(), clock: Clock);
            Gate = new WhatsAppSenderGate(
                gateOptions ?? new WhatsAppSenderGateOptions(), new ChannelRateLimiter(Clock), _verification, _links, brands,
                Unknown, Settings, Clock);
            _worker = new WhatsAppInboxWorker(
                _inbox,
                new WhatsAppInboundNormalizer(),
                new InMemoryWhatsAppProcessedEventStore(),
                new InMemoryChannelConversationResolver(TestFixtures.OptionsWrapper(options)),
                new InMemoryHumanHandoffService(),
                Outbox,
                new WhatsAppStatusProcessor(Outbox),
                Agent,
                // Only the file test carries media.
                downloader!,
                TestFixtures.OptionsWrapper(options),
                Clock,
                senderGate: Gate,
                agents: agents,
                documents: documents,
                runStore: runStore,
                confirmations: confirmations,
                homeOptions: new HomeOptions());
        }

        public MutableTimeProvider Clock { get; } = new(TestFixtures.Now);
        public InMemoryChannelOutboxStore Outbox { get; } = new();
        public FakeAgentRuntime Agent { get; } = new((_, _) => FakeAgentRuntime.Output("ok"));
        public WhatsAppSenderGate Gate { get; }
        public InMemoryChannelUnknownSenderCounter Unknown { get; } = new();
        public InMemoryWhatsAppSettingsStore Settings { get; } = new();

        public async Task<long> UnknownCountAsync()
            => (await Unknown.GetAsync("tenant-1", "whatsapp", TestContext.Current.CancellationToken)).Messages;

        public async Task<string?> ActiveBrandAsync()
            => Assert.Single(await _links.ListAsync("tenant-1", TestContext.Current.CancellationToken)).ActiveBrandId;

        public async Task<ChannelLinkCode> AuthorizeAsync()
        {
            var token = TestContext.Current.CancellationToken;
            var link = await _verification.AuthorizeAsync("tenant-1", "whatsapp", "1234", Number, "user-1", "admin-1", token);
            // The code flow is for links still awaiting confirmation.
            Assert.True(await _links.TryUpdateAsync(link! with { State = ChannelSenderLinkState.AwaitingConfirmation }, token));
            return (await _verification.CreateCodeAsync("tenant-1", link!.Id, "user-1", token))!;
        }

        public async Task LinkAsync() => await ReceiveAsync("wamid.link", (await AuthorizeAsync()).Message);

        public async Task ReceiveAsync(string id, string text, bool raw = false)
        {
            // Old enough to be past the debounce window.
            var at = Clock.GetUtcNow().AddMinutes(-1).ToUnixTimeSeconds();
            var body = raw ? text : "\"type\":\"text\",\"text\":{\"body\":\"" + text + "\"}";
            var payload = $$$"""
                {"object":"whatsapp_business_account","entry":[{"id":"WABA","changes":[{"field":"messages","value":{
                "metadata":{"phone_number_id":"1234"},"messages":[{"from":"{{{Number}}}","id":"{{{id}}}","timestamp":"{{{at}}}",
                {{{body}}}}]}}]}]}
                """;
            await _inbox.StoreAsync(Encoding.UTF8.GetBytes(payload), "sha256=test", Clock.GetUtcNow(), TestContext.Current.CancellationToken);
            await _worker.ProcessInboxAsync(10, TestContext.Current.CancellationToken);
        }
    }
}
