using System.Runtime.CompilerServices;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Home.Domain;
using Lari.AI.Core.Home.Ports;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Voice.Domain;
using Lari.AI.Core.Voice.Links;
using Lari.AI.Testing.AlexaSimulator;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Lari.AI.Channels.Alexa.Tests;

public sealed class AlexaSkillTests : IDisposable
{
    private readonly AlexaRequestSimulator _simulator = new();
    private readonly AlexaTestCertificates _untrusted = new();
    private readonly FakeRuntime _runtime = new();
    private readonly AlexaAmazonStub _amazon;

    public AlexaSkillTests() => _amazon = new AlexaAmazonStub(_simulator, _untrusted);

    [Fact]
    public async Task Every_scenario_has_the_expected_outcome()
    {
        foreach (var scenario in AlexaScenarios.All(_simulator, _untrusted))
        {
            await using var provider = Build();
            var handler = provider.GetRequiredService<AlexaSkillHandler>();
            AlexaResult result = new(0);
            foreach (var request in scenario.Requests)
            {
                result = await Send(handler, request);
            }

            var expected = scenario.Outcome == AlexaExpectedOutcome.Rejected ? 400 : 200;
            Assert.True(expected == result.Status, $"{scenario.Name}: {result.Status}");
            if (scenario.Outcome == AlexaExpectedOutcome.LinkAccountRequired)
            {
                Assert.Equal("LinkAccount", (string?)result.Body!["response"]!["card"]!["type"]);
            }
        }
    }

    [Fact]
    public async Task Each_stage_of_a_request_is_timed()
    {
        var stages = new System.Collections.Concurrent.ConcurrentBag<string>();
        using var listener = new System.Diagnostics.Metrics.MeterListener
        {
            InstrumentPublished = (instrument, subscriber) =>
            {
                if (instrument.Name == AlexaMetrics.Instrument)
                {
                    subscriber.EnableMeasurementEvents(instrument);
                }
            }
        };
        listener.SetMeasurementEventCallback<double>((_, _, tags, _) =>
        {
            foreach (var tag in tags)
            {
                stages.Add((string)tag.Value!);
            }
        });
        listener.Start();

        await using var provider = Build();
        await Send(provider.GetRequiredService<AlexaSkillHandler>(), _simulator.Create(_simulator.Ask("que horas são")));

        // The meter is of the process, so other tests may add more of the same stages.
        foreach (var stage in new[] { "verify", "spend_gate", "agent_run", "total" })
        {
            Assert.Contains(stage, stages);
        }
    }

    [Fact]
    public async Task The_test_root_is_not_trusted_without_injection()
    {
        await using var provider = Build(trustTestRoot: false);
        var result = await Send(provider.GetRequiredService<AlexaSkillHandler>(), _simulator.Create(_simulator.Launch()));
        Assert.Equal(400, result.Status);
    }

    [Fact]
    public async Task A_disabled_channel_answers_not_found()
    {
        await using var provider = Build(enabled: false);
        var result = await Send(provider.GetRequiredService<AlexaSkillHandler>(), _simulator.Create(_simulator.Launch()));
        Assert.Equal(404, result.Status);
    }

    [Fact]
    public async Task A_visitor_run_is_marked_as_voice_and_has_no_permission()
    {
        await using var provider = Build();
        var result = await Send(
            provider.GetRequiredService<AlexaSkillHandler>(), _simulator.Create(_simulator.Ask("que horas são")));

        Assert.Contains("pronto", Speech(result), StringComparison.Ordinal);
        var run = Assert.Single(_runtime.Requests);
        Assert.Equal(InputOrigin.AlexaVoice, run.InputOrigin);
        Assert.True(run.InputOrigin.IsVoice());
        Assert.True(run.RequireApprovalForChanges);
        Assert.Empty(run.PermissionCeiling!);
        Assert.Equal([HomeToolNames.ActLow], run.ChangeToolsWithoutApproval);
    }

    [Fact]
    public async Task A_slow_run_sends_a_progressive_response_and_is_delivered_by_resume()
    {
        _runtime.Gate = new TaskCompletionSource();
        await using var provider = Build(deadline: TimeSpan.FromSeconds(2));
        var handler = provider.GetRequiredService<AlexaSkillHandler>();

        var first = await Send(handler, _simulator.Create(_simulator.Ask("demora")));
        Assert.Contains("Ainda estou vendo", Speech(first), StringComparison.Ordinal);
        Assert.Single(_amazon.Directives);

        _runtime.Gate.SetResult();
        var second = await Send(handler, _simulator.Create(_simulator.Resume()));
        Assert.Contains("pronto", Speech(second), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_spoken_code_links_the_voice_and_never_reaches_the_agent()
    {
        await using var provider = Build();
        var handler = provider.GetRequiredService<AlexaSkillHandler>();
        var links = provider.GetRequiredService<VoiceLinkService>();
        var issued = await links.IssueCodeAsync("default", "ana", TestContext.Current.CancellationToken);

        var linked = await Send(handler, _simulator.Create(_simulator.Ask($"meu código é {issued.Code}") with { PersonId = "p1" }));
        Assert.Contains("vinculada", Speech(linked), StringComparison.Ordinal);
        Assert.Empty(_runtime.Requests);

        await Send(handler, _simulator.Create(_simulator.Ask("apaga a luz") with { PersonId = "p1" }));
        var run = Assert.Single(_runtime.Requests);
        Assert.Equal("ana", run.UserId);
        Assert.Equal([LariPermissions.RunsExecute, LariPermissions.ToolsExecute], run.PermissionCeiling);
        Assert.True(run.RequireApprovalForChanges);
        Assert.Equal([HomeToolNames.ActLow], run.ChangeToolsWithoutApproval);
    }

    [Theory]
    [InlineData(true, "Pronto.", 0)]
    [InlineData(false, "Não consegui", 0)]
    [InlineData(null, "pronto", 1)]
    public async Task A_shortcut_spares_the_agent_only_when_it_tried_something(bool? outcome, string speech, int runs)
    {
        var shortcut = new FakeShortcut(outcome);
        await using var provider = Build(shortcut: shortcut);
        var handler = provider.GetRequiredService<AlexaSkillHandler>();
        var links = provider.GetRequiredService<VoiceLinkService>();
        var issued = await links.IssueCodeAsync("default", "ana", TestContext.Current.CancellationToken);
        await links.RedeemAsync("default", "p1", issued.Code, TestContext.Current.CancellationToken);

        var result = await Send(handler, _simulator.Create(_simulator.Ask("apaga a luz da sala") with { PersonId = "p1" }));

        Assert.Contains(speech, Speech(result), StringComparison.Ordinal);
        Assert.Equal(runs, _runtime.Requests.Count);
        var asked = Assert.Single(shortcut.Requests);
        Assert.Equal(("turn_off", "luz da sala", "ana"), (asked.Action, asked.Name, asked.Context.UserId));
        Assert.Equal(InputOrigin.AlexaVoice, asked.Context.InputOrigin);
    }

    [Fact]
    public async Task A_visitor_never_takes_the_shortcut()
    {
        var shortcut = new FakeShortcut(true);
        await using var provider = Build(shortcut: shortcut);

        await Send(provider.GetRequiredService<AlexaSkillHandler>(), _simulator.Create(_simulator.Ask("apaga a luz da sala")));

        Assert.Empty(shortcut.Requests);
        Assert.Single(_runtime.Requests);
    }

    [Theory]
    [InlineData("acende a luz da sala", "turn_on", "luz da sala")]
    [InlineData("por favor, desligue o ventilador.", "turn_off", "ventilador")]
    [InlineData("não apaga a luz", null, null)]
    [InlineData("abre o portão", null, null)]
    public void Only_short_on_and_off_commands_are_read(string query, string? action, string? name)
    {
        var command = AlexaShortcutResolver.Parse(query);

        Assert.Equal(action, command?.Action);
        Assert.Equal(name, command?.Name);
    }

    [Fact]
    public async Task A_code_is_dropped_after_five_tries_and_unlinking_is_immediate()
    {
        var links = new VoiceLinkService(new InMemoryVoiceLinkStore());
        var token = TestContext.Current.CancellationToken;
        var issued = await links.IssueCodeAsync("default", "ana", token);
        var wrong = issued.Code == "000000" ? "000001" : "000000";
        for (var attempt = 0; attempt < VoiceLinkService.MaxCodeAttempts; attempt++)
        {
            Assert.Null(await links.RedeemAsync("default", "p1", wrong, token));
        }

        Assert.Null(await links.RedeemAsync("default", "p1", issued.Code, token));

        var fresh = await links.IssueCodeAsync("default", "ana", token);
        var link = await links.RedeemAsync("default", "p1", fresh.Code, token);
        Assert.NotNull(link);
        Assert.Null(await links.RedeemAsync("default", "p2", fresh.Code, token));
        Assert.False(await links.UnlinkAsync("default", "bia", link.Id, token));
        Assert.True(await links.UnlinkAsync("default", "ana", link.Id, token));
        Assert.Null(await links.FindAsync("default", "p1", token));
    }

    [Fact]
    public async Task A_yes_said_before_the_question_was_heard_delivers_the_question()
    {
        _runtime.Gate = new TaskCompletionSource();
        var confirmations = new Confirmations();
        await using var provider = Build(deadline: TimeSpan.FromSeconds(2), confirmations: confirmations);
        var handler = provider.GetRequiredService<AlexaSkillHandler>();
        var links = provider.GetRequiredService<VoiceLinkService>();
        var issued = await links.IssueCodeAsync("default", "ana", TestContext.Current.CancellationToken);
        await links.RedeemAsync("default", "p1", issued.Code, TestContext.Current.CancellationToken);

        await Send(handler, _simulator.Create(_simulator.Ask("liga o ar") with { PersonId = "p1" }));
        confirmations.Waiting = true;
        _runtime.Gate.SetResult();
        var answer = await Send(handler, _simulator.Create(_simulator.Ask("sim") with { PersonId = "p1" }));

        Assert.Contains("Confirma", Speech(answer), StringComparison.Ordinal);
        Assert.Single(_runtime.Requests);
    }

    [Fact]
    public async Task Stop_ends_the_session()
    {
        await using var provider = Build();
        var result = await Send(provider.GetRequiredService<AlexaSkillHandler>(), _simulator.Create(_simulator.Stop()));
        Assert.True((bool)result.Body!["response"]!["shouldEndSession"]!);
    }

    [Fact]
    public void Speech_is_escaped_and_short()
    {
        Assert.Equal("<speak>a &amp; b &lt;x</speak>", AlexaSpeech.Ssml("**a** & b <x"));
        Assert.True(AlexaSpeech.Ssml(new string('a', 2000)).Length < 700);
    }

    public void Dispose()
    {
        _amazon.Dispose();
        _simulator.Dispose();
        _untrusted.Dispose();
    }

    private static string Speech(AlexaResult result)
        => (string)result.Body!["response"]!["outputSpeech"]!["ssml"]!;

    private static Task<AlexaResult> Send(AlexaSkillHandler handler, AlexaSimulatedRequest request)
        => handler.HandleAsync(
            request.Body, request.SignatureCertChainUrl, request.Signature256, TestContext.Current.CancellationToken);

    private ServiceProvider Build(bool enabled = true, bool trustTestRoot = true, TimeSpan? deadline = null,
        IHomeShortcut? shortcut = null, ISpokenConfirmation? confirmations = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Modules:alexa:Enabled"] = enabled.ToString(),
            ["Modules:alexa:SkillId"] = _simulator.Options.SkillId,
            ["Modules:alexa:TenantId"] = "default",
            ["Modules:alexa:RouterAgentId"] = Guid.NewGuid().ToString(),
            ["Modules:alexa:VisitorAgentId"] = Guid.NewGuid().ToString(),
        }).Build());
        services.AddSingleton<IAgentRuntime>(_runtime);
        services.AddSingleton<IAlexaAccessTokenValidator>(new Tokens(_simulator.Options));
        if (trustTestRoot)
        {
            services.AddSingleton(new AlexaTestTrust(_simulator.Certificates.Root, _simulator.Options.ApiEndpoint.Host));
        }

        services.AddSingleton<IAlexaSpendGate>(new OpenSpendGate());
        if (shortcut is not null)
        {
            services.AddSingleton(shortcut);
        }

        if (confirmations is not null)
        {
            services.AddSingleton(confirmations);
        }

        services.AddAlexaSkill();
        services.AddHttpClient(AlexaRequestVerifier.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => _amazon);
        if (deadline is { } value)
        {
            services.PostConfigure<AlexaOptions>(options => options.ResponseDeadline = value);
        }

        return services.BuildServiceProvider();
    }

    private sealed class Tokens(AlexaSimulatorOptions options) : IAlexaAccessTokenValidator
    {
        public ValueTask<AlexaGrant?> ValidateAsync(string accessToken, CancellationToken cancellationToken = default)
        {
            AlexaGrant? grant = accessToken == options.AccessToken
                ? new("default", "link", [AlexaRequestVerifier.VoiceScope])
                : accessToken == options.WrongScopeAccessToken ? new("default", "link", []) : null;
            return ValueTask.FromResult(grant);
        }
    }

    private sealed class Confirmations : ISpokenConfirmation
    {
        public bool Waiting { get; set; }

        public ValueTask<bool> ConfirmAsync(string tenantId, string userId, string sessionId, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(Waiting);

        public ValueTask<string?> QuestionAsync(
            string tenantId, string userId, string sessionId, Guid runId, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(Waiting ? "Confirma: ligar Ar?" : null);

        public ValueTask WithdrawAsync(string tenantId, string userId, string sessionId, CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;
    }

    private sealed class FakeShortcut(bool? outcome) : IHomeShortcut
    {
        public List<HomeShortcutRequest> Requests { get; } = [];

        public ValueTask<bool?> TryRunAsync(HomeShortcutRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return ValueTask.FromResult(outcome);
        }
    }

    private sealed class OpenSpendGate : IAlexaSpendGate
    {
        public ValueTask<bool> AllowsAsync(string tenantId, string agentId, CancellationToken cancellationToken) => ValueTask.FromResult(true);
    }

    private sealed class FakeRuntime : IAgentRuntime
    {
        public List<AgentRunRequest> Requests { get; } = [];

        public TaskCompletionSource? Gate { get; set; }

        public async IAsyncEnumerable<AgentRunEvent> RunAsync(
            AgentRunRequest request, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            if (Gate is not null)
            {
                await Gate.Task.WaitAsync(cancellationToken);
            }

            yield return new AgentRunEvent(AgentRunEventType.OutputDeltaProduced, "pronto", DateTimeOffset.UtcNow)
            {
                RunId = new AgentRunId(request.RunId!.Value),
            };
        }

        public IAsyncEnumerable<AgentRunEvent> ResumeAsync(
            AgentRunId runId, string tenantId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task ApproveToolAsync(
            AgentRunId runId, string tenantId, string toolCallId, string? decidedBy = null,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task RejectToolAsync(
            AgentRunId runId, string tenantId, string toolCallId, string? reason = null, string? decidedBy = null,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }
}
