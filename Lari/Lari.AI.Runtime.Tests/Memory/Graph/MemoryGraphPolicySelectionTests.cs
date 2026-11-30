using System.Text.Json;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Graph;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Runtime.Memory.Graph;
using Lari.AI.Runtime.Memory.Graph.Extraction;
using Lari.AI.Runtime.Memory.Infrastructure.InMemory;
using Microsoft.Extensions.AI;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Memory.Graph;

/// <summary>
/// The provider and model of the memory graph extraction come from the tenant memory policy, then the host settings, then the default
/// chat provider of the tenant; the host switch stays the master. Covers the resolver order, the clients, the model passed per call,
/// the billing attribution and the safe fall back to the host default.
/// </summary>
public sealed class MemoryGraphPolicySelectionTests
{
    private const string Tenant = "t1";
    private const string Memory = "Trabalho na Acme Logística e moro em Belo Horizonte.";

    private static string Answer()
        => JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            entities = new[] { new { @ref = "e1", name = "Acme Logística", type = "organization", quote = "Acme Logística", confidence = 0.95 } },
            relations = new[]
            {
                new { source = "user", type = "works_at", target = "e1", quote = "Trabalho na Acme Logística", confidence = 0.9, polarity = "affirmed", modality = "actual" }
            }
        });

    private const string Entailed = "{\"results\":[{\"n\":1,\"entailed\":true}]}";

    /// <summary>The client of a name when the tenant has it; a name nobody has resolves to the default client (the lenient path) or to nothing (the exact path).</summary>
    private sealed class NamedResolver(IChatClient defaultClient, params (string Name, IChatClient Client)[] named) : IMemoryGraphChatClientResolver
    {
        public List<string?> Requested { get; } = [];

        public List<string> RequestedExact { get; } = [];

        public ValueTask<IChatClient?> ResolveAsync(string? clientName, string tenantId, CancellationToken cancellationToken)
        {
            Requested.Add(clientName);
            var match = named.FirstOrDefault(entry => string.Equals(entry.Name, clientName, StringComparison.OrdinalIgnoreCase));
            return ValueTask.FromResult<IChatClient?>(match.Client ?? defaultClient);
        }

        public ValueTask<IChatClient?> ResolveExactAsync(string clientName, string tenantId, CancellationToken cancellationToken)
        {
            RequestedExact.Add(clientName);
            var match = named.FirstOrDefault(entry => string.Equals(entry.Name, clientName, StringComparison.OrdinalIgnoreCase));
            return ValueTask.FromResult<IChatClient?>(match.Client);
        }
    }

    private static MemoryGraphOptions Host(
        bool enabled = true, string? extractionClient = null, string? extractionModel = null, string? verificationClient = null,
        string? verificationModel = null, MemoryGraphVerificationMode mode = MemoryGraphVerificationMode.Off, double minConfidence = 0.6)
        => new()
        {
            Enabled = enabled,
            Extraction = new() { ChatClient = extractionClient, Model = extractionModel, MinConfidence = minConfidence },
            Verification = new() { ChatClient = verificationClient, Model = verificationModel, Mode = mode }
        };

    private static async Task<InMemoryMemoryPolicyStore> StoreAsync(MemoryGraphExtractionPolicy? graph)
    {
        var store = new InMemoryMemoryPolicyStore();
        await store.UpsertAsync(
            new MemoryGovernancePolicy(Tenant, null, true, null, DateTimeOffset.UtcNow, "admin", graph), TestContext.Current.CancellationToken);
        return store;
    }

    private static MemoryGraphSettingsResolver Resolver(NamedResolver clients, MemoryGraphOptions options, IMemoryPolicyStore? store)
        => new(clients, options, store);

    private static QueueChatClient Client(string provider, string model = "default-model")
        => new() { ProviderName = provider, DefaultModel = model };

    // ---- the resolver order --------------------------------------------------------------------------------------

    [Fact]
    public async Task WithNoPolicyAndNoHostChoice_TheTenantDefaultProviderServes()
    {
        var resolver = Resolver(new NamedResolver(Client("tenant-default")), Host(), await StoreAsync(null));

        var settings = await resolver.GetAsync(Tenant, TestContext.Current.CancellationToken);

        Assert.True(settings.Enabled);
        Assert.Null(settings.Extraction.Provider);
        Assert.Equal(MemoryGraphSettingSources.TenantDefault, settings.Extraction.Source);
        Assert.True(settings.VerificationInheritsExtraction);
        Assert.Equal(MemoryGraphSettingSources.Host, settings.VerificationModeSource);
    }

    [Fact]
    public async Task TheHostChoiceIsTheDefault_AndThePolicyWinsOverIt()
    {
        var host = Host(extractionClient: "openai", extractionModel: "host-model");
        var hostOnly = await Resolver(new NamedResolver(Client("x")), host, await StoreAsync(null)).GetAsync(Tenant, TestContext.Current.CancellationToken);
        Assert.Equal(("openai", "host-model", MemoryGraphSettingSources.Host), (hostOnly.Extraction.Provider, hostOnly.Extraction.Model, hostOnly.Extraction.Source));

        var policy = new MemoryGraphExtractionPolicy(Provider: "anthropic", Model: "claude-small");
        var overridden = await Resolver(new NamedResolver(Client("x")), host, await StoreAsync(policy)).GetAsync(Tenant, TestContext.Current.CancellationToken);
        Assert.Equal(("anthropic", "claude-small", MemoryGraphSettingSources.Policy), (overridden.Extraction.Provider, overridden.Extraction.Model, overridden.Extraction.Source));
    }

    [Fact]
    public async Task ThePolicyProviderWithoutModel_DoesNotInheritTheModelOfAnotherProvider()
    {
        var host = Host(extractionClient: "openai", extractionModel: "gpt-host");
        var store = await StoreAsync(new MemoryGraphExtractionPolicy(Provider: "anthropic"));

        var settings = await Resolver(new NamedResolver(Client("x")), host, store).GetAsync(Tenant, TestContext.Current.CancellationToken);

        Assert.Equal("anthropic", settings.Extraction.Provider);
        Assert.Null(settings.Extraction.Model);
    }

    [Fact]
    public async Task VerificationInheritsTheExtraction_UntilTheHostOrThePolicyChoosesOne()
    {
        var policy = new MemoryGraphExtractionPolicy(Provider: "anthropic", Model: "claude-small");
        var inherited = await Resolver(new NamedResolver(Client("x")), Host(), await StoreAsync(policy)).GetAsync(Tenant, TestContext.Current.CancellationToken);
        Assert.True(inherited.VerificationInheritsExtraction);
        Assert.Equal("anthropic", inherited.Verification.Provider);
        Assert.Equal("claude-small", inherited.Verification.Model);

        var host = Host(verificationClient: "openai", verificationModel: "gpt-check");
        var fromHost = await Resolver(new NamedResolver(Client("x")), host, await StoreAsync(policy)).GetAsync(Tenant, TestContext.Current.CancellationToken);
        Assert.False(fromHost.VerificationInheritsExtraction);
        Assert.Equal(("openai", "gpt-check", MemoryGraphSettingSources.Host), (fromHost.Verification.Provider, fromHost.Verification.Model, fromHost.Verification.Source));

        var withPolicy = new MemoryGraphExtractionPolicy(VerificationProvider: "google", VerificationModel: "gemini-check");
        var fromPolicy = await Resolver(new NamedResolver(Client("x")), host, await StoreAsync(withPolicy)).GetAsync(Tenant, TestContext.Current.CancellationToken);
        Assert.Equal(("google", "gemini-check", MemoryGraphSettingSources.Policy), (fromPolicy.Verification.Provider, fromPolicy.Verification.Model, fromPolicy.Verification.Source));
    }

    [Fact]
    public async Task TheHostSwitchIsTheMaster_ThePolicyCanTurnTheExtractionOffButNeverOn()
    {
        var on = new MemoryGraphExtractionPolicy(Enabled: MemoryGraphExtractionSwitch.On);
        var off = new MemoryGraphExtractionPolicy(Enabled: MemoryGraphExtractionSwitch.Off);
        var clients = new NamedResolver(Client("x"));

        var hostOffPolicyOn = await Resolver(clients, Host(enabled: false), await StoreAsync(on)).GetAsync(Tenant, TestContext.Current.CancellationToken);
        var hostOnPolicyOff = await Resolver(clients, Host(), await StoreAsync(off)).GetAsync(Tenant, TestContext.Current.CancellationToken);
        var hostOnPolicyOn = await Resolver(clients, Host(), await StoreAsync(on)).GetAsync(Tenant, TestContext.Current.CancellationToken);
        var hostOnInherit = await Resolver(clients, Host(), await StoreAsync(null)).GetAsync(Tenant, TestContext.Current.CancellationToken);

        Assert.False(hostOffPolicyOn.Enabled);
        Assert.False(hostOnPolicyOff.Enabled);
        Assert.True(hostOnPolicyOn.Enabled);
        Assert.True(hostOnInherit.Enabled);
    }

    [Fact]
    public async Task VerificationModeAndMinConfidence_ComeFromThePolicyWhenSet()
    {
        var host = Host(mode: MemoryGraphVerificationMode.Relations, minConfidence: 0.6);
        var policy = new MemoryGraphExtractionPolicy(VerificationMode: MemoryGraphVerificationMode.All, MinConfidence: 0.8);

        var settings = await Resolver(new NamedResolver(Client("x")), host, await StoreAsync(policy)).GetAsync(Tenant, TestContext.Current.CancellationToken);
        var inherited = await Resolver(new NamedResolver(Client("x")), host, await StoreAsync(null)).GetAsync(Tenant, TestContext.Current.CancellationToken);

        Assert.Equal((MemoryGraphVerificationMode.All, MemoryGraphSettingSources.Policy), (settings.VerificationMode, settings.VerificationModeSource));
        Assert.Equal((0.8, MemoryGraphSettingSources.Policy), (settings.MinConfidence, settings.MinConfidenceSource));
        Assert.Equal((MemoryGraphVerificationMode.Relations, MemoryGraphSettingSources.Host), (inherited.VerificationMode, inherited.VerificationModeSource));
        Assert.Equal((0.6, MemoryGraphSettingSources.Host), (inherited.MinConfidence, inherited.MinConfidenceSource));
    }

    [Fact]
    public async Task APolicyThatCannotBeRead_IsLoggedAndTheHostSettingsApply()
    {
        var store = new Mock<IMemoryPolicyStore>();
        store.Setup(candidate => candidate.GetAsync(Tenant, It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("db down"));

        var settings = await Resolver(new NamedResolver(Client("x")), Host(extractionClient: "openai"), store.Object)
            .GetAsync(Tenant, TestContext.Current.CancellationToken);

        Assert.True(settings.Enabled);
        Assert.Equal(("openai", MemoryGraphSettingSources.Host), (settings.Extraction.Provider, settings.Extraction.Source));
    }

    // ---- the clients ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task ThePolicyProvider_ServesWhenUsable_AndTheHostDefaultIsTheFallback()
    {
        var hostClient = Client("host");
        var policyClient = Client("policy");
        var clients = new NamedResolver(hostClient, ("anthropic", policyClient));
        var resolver = Resolver(clients, Host(), await StoreAsync(new MemoryGraphExtractionPolicy(Provider: "anthropic", Model: "claude-small")));

        var settings = await resolver.GetAsync(Tenant, TestContext.Current.CancellationToken);
        var targets = await resolver.ResolveTargetsAsync(settings, Tenant, TestContext.Current.CancellationToken);

        Assert.NotNull(targets);
        Assert.Same(policyClient, targets.Extraction.Client);
        Assert.Equal("claude-small", targets.Extraction.ModelId);
        Assert.Equal(MemoryGraphSettingSources.Policy, targets.Extraction.Source);
        Assert.Same(hostClient, targets.ExtractionFallback!.Client);
        Assert.Equal(["anthropic"], clients.RequestedExact);
    }

    [Fact]
    public async Task APolicyProviderThatIsNotUsable_FallsBackToTheHostDefault()
    {
        var hostClient = Client("host");
        var resolver = Resolver(
            new NamedResolver(hostClient), Host(extractionModel: "host-model"),
            await StoreAsync(new MemoryGraphExtractionPolicy(Provider: "gone", Model: "m")));

        var settings = await resolver.GetAsync(Tenant, TestContext.Current.CancellationToken);
        var targets = await resolver.ResolveTargetsAsync(settings, Tenant, TestContext.Current.CancellationToken);

        Assert.Same(hostClient, targets!.Extraction.Client);
        Assert.Equal("host-model", targets.Extraction.ModelId);
        Assert.Equal(MemoryGraphSettingSources.Host, targets.Extraction.Source);
        Assert.Null(targets.ExtractionFallback);
    }

    [Fact]
    public async Task WithNoClientAtAll_NoTargetsExist()
    {
        var clients = new Mock<IMemoryGraphChatClientResolver>();
        clients.Setup(candidate => candidate.ResolveAsync(It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(ValueTask.FromResult<IChatClient?>(null));
        var resolver = new MemoryGraphSettingsResolver(clients.Object, Host(), await StoreAsync(null));

        var settings = await resolver.GetAsync(Tenant, TestContext.Current.CancellationToken);

        Assert.Null(await resolver.ResolveTargetsAsync(settings, Tenant, TestContext.Current.CancellationToken));
    }

    // ---- the extraction ------------------------------------------------------------------------------------------

    private static GroundedMemoryGraphExtractor Extractor(
        NamedResolver clients, MemoryGraphOptions options, IMemoryPolicyStore? store, RecordingUsageRecorder? usage = null)
    {
        var settings = new MemoryGraphSettingsResolver(clients, options, store);
        return new GroundedMemoryGraphExtractor(clients, options, options.Validate(), usage, logger: null, settings);
    }

    private static MemoryGraphExtractionRequest Request() => new(Tenant, "u1", "m1", Memory);

    [Fact]
    public async Task TheModelOfThePolicy_IsPassedPerCall_AndTheUsageIsAttributedToIt()
    {
        var policyClient = Client("anthropic", "claude-default").Enqueue(Answer());
        var hostClient = Client("host");
        var usage = new RecordingUsageRecorder();
        var extractor = Extractor(
            new NamedResolver(hostClient, ("anthropic", policyClient)),
            Host(),
            await StoreAsync(new MemoryGraphExtractionPolicy(Provider: "anthropic", Model: "claude-small")),
            usage);

        await extractor.ExtractAsync(Request(), TestContext.Current.CancellationToken);

        Assert.Equal("claude-small", Assert.Single(policyClient.Calls).Options!.ModelId);
        Assert.Empty(hostClient.Calls);
        // The recorder gets the chosen model (this client does not echo one back); the purpose is unchanged.
        var recorded = Assert.Single(usage.Models);
        Assert.Equal(EmbeddingUsagePurpose.MemoryGraphExtraction, recorded.Purpose);
        Assert.Equal("anthropic", recorded.Provider);
        Assert.Equal("claude-small", recorded.Model);
    }

    [Fact]
    public async Task WithoutAChosenModel_NoModelIsSent_AndTheProviderDefaultIsRecorded()
    {
        var client = Client("anthropic", "claude-default").Enqueue(Answer());
        var usage = new RecordingUsageRecorder();
        var extractor = Extractor(new NamedResolver(client), Host(), await StoreAsync(null), usage);

        await extractor.ExtractAsync(Request(), TestContext.Current.CancellationToken);

        Assert.Null(Assert.Single(client.Calls).Options!.ModelId);
        Assert.Equal("claude-default", Assert.Single(usage.Models).Model);
    }

    [Fact]
    public async Task TheHostModelApplies_WhenThePolicyChoosesNothing()
    {
        var client = Client("anthropic").Enqueue(Answer());
        var extractor = Extractor(new NamedResolver(client), Host(extractionModel: "host-model"), await StoreAsync(null));

        await extractor.ExtractAsync(Request(), TestContext.Current.CancellationToken);

        Assert.Equal("host-model", client.Calls[0].Options!.ModelId);
    }

    [Fact]
    public async Task TheVerificationPass_UsesItsOwnProviderAndModel_AndIsBilledAsVerification()
    {
        var extraction = Client("anthropic").Enqueue(Answer());
        var verification = Client("google", "gemini-default").Enqueue(Entailed);
        var usage = new RecordingUsageRecorder();
        var policy = new MemoryGraphExtractionPolicy(
            Provider: "anthropic", Model: "claude-small", VerificationProvider: "google", VerificationModel: "gemini-check",
            VerificationMode: MemoryGraphVerificationMode.Relations);
        var extractor = Extractor(
            new NamedResolver(Client("host"), ("anthropic", extraction), ("google", verification)), Host(), await StoreAsync(policy), usage);

        var result = await extractor.ExtractAsync(Request(), TestContext.Current.CancellationToken);

        Assert.Equal(2, result.Stats.Calls);
        Assert.Equal("claude-small", Assert.Single(extraction.Calls).Options!.ModelId);
        Assert.Equal("gemini-check", Assert.Single(verification.Calls).Options!.ModelId);
        Assert.Equal(
            [(EmbeddingUsagePurpose.MemoryGraphExtraction, "claude-small"), (EmbeddingUsagePurpose.MemoryGraphVerification, "gemini-check")],
            usage.Models.Select(call => (call.Purpose, call.Model)).ToArray());
    }

    [Fact]
    public async Task WithoutAVerificationChoice_TheVerificationUsesTheExtractionProviderAndModel()
    {
        var client = Client("anthropic").Enqueue(Answer()).Enqueue(Entailed);
        var policy = new MemoryGraphExtractionPolicy(Provider: "anthropic", Model: "claude-small", VerificationMode: MemoryGraphVerificationMode.Relations);
        var extractor = Extractor(new NamedResolver(Client("host"), ("anthropic", client)), Host(), await StoreAsync(policy));

        await extractor.ExtractAsync(Request(), TestContext.Current.CancellationToken);

        Assert.Equal(2, client.Calls.Count);
        Assert.All(client.Calls, call => Assert.Equal("claude-small", call.Options!.ModelId));
    }

    [Fact]
    public async Task ThePolicyVerificationMode_IsHonoured()
    {
        // Host: Relations. Policy: Off, so the second call is never made.
        var client = Client("anthropic").Enqueue(Answer());
        var policy = new MemoryGraphExtractionPolicy(VerificationMode: MemoryGraphVerificationMode.Off);
        var extractor = Extractor(
            new NamedResolver(client), Host(mode: MemoryGraphVerificationMode.Relations), await StoreAsync(policy));

        await extractor.ExtractAsync(Request(), TestContext.Current.CancellationToken);

        Assert.Single(client.Calls);
    }

    [Fact]
    public async Task ThePolicyMinConfidence_DropsWhatTheHostThresholdWouldKeep()
    {
        var kept = Client("a").Enqueue(Answer());
        var host = Host(minConfidence: 0.6);
        var result = await Extractor(new NamedResolver(kept), host, await StoreAsync(null)).ExtractAsync(Request(), TestContext.Current.CancellationToken);
        Assert.Single(result.Relations);

        var strict = Client("a").Enqueue(Answer());
        var policy = new MemoryGraphExtractionPolicy(MinConfidence: 0.99);
        var dropped = await Extractor(new NamedResolver(strict), host, await StoreAsync(policy)).ExtractAsync(Request(), TestContext.Current.CancellationToken);
        Assert.Empty(dropped.Relations);
        Assert.Empty(dropped.Entities);
    }

    [Fact]
    public async Task ATenantWhosePolicySaysOff_IsNotExtracted()
    {
        var client = Client("anthropic").Enqueue(Answer());
        var extractor = Extractor(
            new NamedResolver(client), Host(), await StoreAsync(new MemoryGraphExtractionPolicy(Enabled: MemoryGraphExtractionSwitch.Off)));

        var failure = await Assert.ThrowsAsync<MemoryGraphExtractionException>(
            () => extractor.ExtractAsync(Request(), TestContext.Current.CancellationToken));

        Assert.Equal(MemoryGraphErrorCodes.Disabled, failure.Code);
        Assert.True(MemoryGraphErrorCodes.IsFinal(failure.Code));
        Assert.Empty(client.Calls);
    }

    [Fact]
    public async Task AModelTheProviderRefuses_FallsBackToTheHostDefaultForThatMemory()
    {
        var policyClient = Client("anthropic").EnqueueFailure(new InvalidOperationException("model not found"));
        var hostClient = Client("host").Enqueue(Answer());
        var extractor = Extractor(
            new NamedResolver(hostClient, ("anthropic", policyClient)),
            Host(extractionModel: "host-model"),
            await StoreAsync(new MemoryGraphExtractionPolicy(Provider: "anthropic", Model: "no-such-model")));

        var result = await extractor.ExtractAsync(Request(), TestContext.Current.CancellationToken);

        Assert.Single(result.Relations);
        Assert.Single(policyClient.Calls);
        Assert.Equal("host-model", Assert.Single(hostClient.Calls).Options!.ModelId);
    }

    [Fact]
    public async Task WhenThePolicyAndTheHostDefaultBothFail_TheMemoryReportsAProviderError()
    {
        var policyClient = Client("anthropic").EnqueueFailure(new InvalidOperationException("a"));
        var hostClient = Client("host").EnqueueFailure(new InvalidOperationException("b"));
        var extractor = Extractor(
            new NamedResolver(hostClient, ("anthropic", policyClient)),
            Host(),
            await StoreAsync(new MemoryGraphExtractionPolicy(Provider: "anthropic", Model: "m")));

        var failure = await Assert.ThrowsAsync<MemoryGraphExtractionException>(
            () => extractor.ExtractAsync(Request(), TestContext.Current.CancellationToken));

        Assert.Equal(MemoryGraphErrorCodes.ProviderError, failure.Code);
    }

    // ---- the save hook -------------------------------------------------------------------------------------------

    private sealed class CountingQueue : IMemoryGraphJobQueue
    {
        public List<MemoryGraphJob> Jobs { get; } = [];

        public ValueTask EnqueueAsync(MemoryGraphJob job, CancellationToken cancellationToken = default)
        {
            Jobs.Add(job);
            return ValueTask.CompletedTask;
        }
    }

    private static UserMemory Saved()
        => new("m1", Memory, Tenant, "u1", "s1", "r1", "general", 3, "test", DateTimeOffset.UtcNow);

    [Fact]
    public async Task TheSaveHook_QueuesNothingForATenantWhosePolicySaysOff_AndQueuesForTheOthers()
    {
        var queue = new CountingQueue();
        var extractor = Mock.Of<IMemoryGraphExtractor>(candidate => candidate.Version == "mg-ext/test");
        var clients = new NamedResolver(Client("x"));

        var off = new MemoryGraphSettingsResolver(clients, Host(), await StoreAsync(new MemoryGraphExtractionPolicy(Enabled: MemoryGraphExtractionSwitch.Off)));
        await new MemoryGraphSaveHook(queue, extractor, settings: off).OnMemorySavedAsync(Saved(), null, null, TestContext.Current.CancellationToken);
        Assert.Empty(queue.Jobs);

        var inherit = new MemoryGraphSettingsResolver(clients, Host(), await StoreAsync(null));
        await new MemoryGraphSaveHook(queue, extractor, settings: inherit).OnMemorySavedAsync(Saved(), null, null, TestContext.Current.CancellationToken);
        Assert.Single(queue.Jobs);
    }
}
