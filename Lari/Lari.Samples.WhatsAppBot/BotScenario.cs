using Lari.AI.Channels.WhatsApp.Simulator;
using System.Net;
using System.Text.RegularExpressions;
using Lari.AI.Channels.Domain;
using Lari.AI.Channels.Ports;
using Lari.AI.Channels.WhatsApp.Contracts;
using Lari.AI.Channels.WhatsApp.Domain;
using Lari.AI.Channels.WhatsApp.Infrastructure;
using Lari.AI.Core.Identity.Domain;
using Lari.Samples.Common;
using Microsoft.Extensions.DependencyInjection;

namespace Lari.Samples.WhatsAppBot;

/// <summary>What the scenario observed, for the smoke test and the JSON output.</summary>
public sealed record BotReport
{
    /// <summary>Status of a verification request with the right token.</summary>
    public int VerifyStatus { get; init; }

    /// <summary>The body of that answer (the challenge echoed back).</summary>
    public string VerifyBody { get; init; } = string.Empty;

    /// <summary>Status of a verification request with a wrong token.</summary>
    public int VerifyWrongTokenStatus { get; init; }

    /// <summary>Status of a post without a signature.</summary>
    public int UnsignedStatus { get; init; }

    /// <summary>Status of a post with a wrong signature.</summary>
    public int BadSignatureStatus { get; init; }

    /// <summary>Agent runs and Graph sends after the two rejected posts and a pump.</summary>
    public (int Runs, int Sends) AfterRejected { get; init; }

    /// <summary>Agent runs and Graph sends after one signed message.</summary>
    public (int Runs, int Sends) AfterFirstMessage { get; init; }

    /// <summary>Agent runs and Graph sends after the same delivery arrived again.</summary>
    public (int Runs, int Sends) AfterDuplicate { get; init; }

    /// <summary>Agent runs and Graph sends after a burst of three messages.</summary>
    public (int Runs, int Sends) AfterBurst { get; init; }

    /// <summary>The outbox status after each status webhook (sent, delivered, read, a late sent).</summary>
    public IReadOnlyList<string> StatusProgression { get; init; } = [];

    /// <summary>Outbox status of the free-text reply that came due outside the 24-hour window.</summary>
    public string HeldStatus { get; init; } = string.Empty;

    /// <summary>Graph sends while that reply was held (not counting the template).</summary>
    public int SendsWhileHeld { get; init; }

    /// <summary>Graph sends after an approved template was enqueued outside the window: a paid one waits too.</summary>
    public int SendsAfterTemplate { get; init; }

    /// <summary>Whether the free-text entry is still held after the template was enqueued.</summary>
    public bool HeldStillPending { get; init; }

    /// <summary>Active handoffs after the handoff command.</summary>
    public int HandoffsAfterCommand { get; init; }

    /// <summary>Runs started by a message sent during the handoff (expected: none).</summary>
    public int RunsDuringHandoff { get; init; }

    /// <summary>The human reply's Graph message type.</summary>
    public string HumanReplyType { get; init; } = string.Empty;

    /// <summary>Runs started by the hand-back message and by the next question.</summary>
    public int RunsAfterHandBack { get; init; }

    /// <summary>Active handoffs after the hand-back command.</summary>
    public int HandoffsAfterHandBack { get; init; }

    /// <summary>Text sent to the customer whose run failed.</summary>
    public string FailureReply { get; init; } = string.Empty;

    /// <summary>Text sent to the customer whose run timed out.</summary>
    public string TimeoutReply { get; init; } = string.Empty;

    /// <summary>Host header of the Graph requests (the loopback address the fake listens on).</summary>
    public IReadOnlyList<string> GraphHosts { get; init; } = [];

    /// <summary>Whether every Graph request carried a bearer token (the token is not recorded).</summary>
    public bool AllGraphRequestsAuthenticated { get; init; }

    /// <summary>Log lines that contain message text, a phone number or a secret (expected: none).</summary>
    public int LeakedLogLines { get; init; }

    /// <summary>Number of log lines written.</summary>
    public int LogLines { get; init; }

    /// <summary>The question with its options and previews, as sent to the customer.</summary>
    public string QuestionText { get; init; } = string.Empty;

    /// <summary>The reply after the customer chose an option.</summary>
    public string AnswerReply { get; init; } = string.Empty;

    /// <summary>Runs started by the request and the chosen number together (expected: one, the number resumes it).</summary>
    public int RunsForQuestion { get; init; }
}

/// <summary>The scripted conversation of the sample. Each step prints what it did and records what it saw.</summary>
public static class BotScenario
{
    private const string CustomerA = "5500000000001";
    private const string CustomerB = "5500000000002";
    private const string CustomerC = "5500000000003";
    private const string CustomerD = "5500000000004";
    private const string CustomerE = "5500000000005";

    /// <summary>Runs the whole conversation against an already started harness.</summary>
    public static async Task<BotReport> RunAsync(BotHarness bot, SampleConsole console, CancellationToken ct)
    {
        var sim = bot.Simulator;
        var graph = bot.Graph;
        var report = new BotReport();

        console.Step("Webhook verification and signatures");
        var (verifyStatus, verifyBody) = await sim.VerifyWithConfiguredTokenAsync("challenge-1234", ct);
        var (wrongStatus, _) = await sim.VerifyAsync("wrong-token", "challenge-1234", ct);
        console.Line($"GET with the verify token      -> {(int)verifyStatus} (echoes the challenge: {verifyBody})");
        console.Line($"GET with a wrong token         -> {(int)wrongStatus}");
        var rejectedBody = sim.TextPayload(CustomerA, "Qual o horário de atendimento?", "wamid.IN-0001");
        var unsigned = await sim.PostAsync(rejectedBody, null, ct);
        var forged = await sim.PostAsync(rejectedBody, "sha256=" + new string('0', 64), ct);
        await bot.SettleAsync(ct);
        console.Line($"POST without a signature       -> {(int)unsigned}");
        console.Line($"POST with a wrong signature    -> {(int)forged}");
        console.Line($"Runs: {bot.Model.RunCount}, Graph sends: {graph.Requests.Count} (nothing ran)");
        report = report with
        {
            VerifyStatus = (int)verifyStatus,
            VerifyBody = verifyBody,
            VerifyWrongTokenStatus = (int)wrongStatus,
            UnsignedStatus = (int)unsigned,
            BadSignatureStatus = (int)forged,
            AfterRejected = (bot.Model.RunCount, graph.Requests.Count)
        };

        console.Step("One signed message becomes one run and one reply");
        // The same text and event id, built now so its timestamp is the current simulated time.
        var firstBody = sim.TextPayload(CustomerA, "Qual o horário de atendimento?", "wamid.IN-0001");
        var accepted = await sim.PostSignedAsync(firstBody, ct);
        console.Line($"POST signed message            -> {(int)accepted}");
        await bot.PumpAsync(ct);
        console.Line($"Inside the debounce window     -> runs: {bot.Model.RunCount} (the worker waits for the burst to end)");
        await bot.SettleAsync(ct);
        console.Line($"After the window               -> runs: {bot.Model.RunCount}, Graph sends: {graph.Requests.Count}");
        console.Line($"Reply: {graph.Requests[^1].Text}");
        report = report with { AfterFirstMessage = (bot.Model.RunCount, graph.Requests.Count) };

        console.Step("A repeated delivery of the same event runs nothing");
        var again = await sim.PostSignedAsync(firstBody, ct);
        await bot.SettleAsync(ct);
        console.Line($"POST same event id again       -> {(int)again}, runs: {bot.Model.RunCount}, Graph sends: {graph.Requests.Count}");
        report = report with { AfterDuplicate = (bot.Model.RunCount, graph.Requests.Count) };

        console.Step("A burst of three messages becomes one run");
        await sim.PostSignedAsync(sim.TextPayload(CustomerA, "Oi"), ct);
        await sim.PostSignedAsync(sim.TextPayload(CustomerA, "Queria saber sobre"), ct);
        await sim.PostSignedAsync(sim.TextPayload(CustomerA, "o prazo de entrega"), ct);
        await bot.SettleAsync(ct);
        console.Line($"Three messages posted          -> runs: {bot.Model.RunCount}, Graph sends: {graph.Requests.Count}");
        console.Line($"Reply: {graph.Requests[^1].Text}");
        report = report with { AfterBurst = (bot.Model.RunCount, graph.Requests.Count) };

        console.Step("Delivery statuses only move forward");
        var firstSend = graph.Requests[0];
        var firstMessageId = bot.Outbox.First(entry => entry.RecipientId == CustomerA).ProviderMessageId!;
        var progression = new List<string>();
        var statusRows = new List<IReadOnlyList<string>>();
        foreach (var status in new[] { "sent", "delivered", "read", "sent" })
        {
            var late = progression.Count == 3;
            await sim.PostSignedAsync(
                sim.StatusPayload(CustomerA, firstMessageId, status, bot.Clock.GetUtcNow().AddSeconds(progression.Count + 1)), ct);
            await bot.PumpAsync(ct);
            var current = bot.Outbox.First(entry => entry.ProviderMessageId == firstMessageId).Status.ToString();
            progression.Add(current);
            statusRows.Add([late ? "sent (late, after read)" : status, current]);
        }

        console.Table("statuses", ["Webhook status", "Outbox status"], statusRows);
        report = report with { StatusProgression = progression };
        _ = firstSend;

        console.Step("Outside the 24-hour window free text and a paid template are held");
        await sim.PostSignedAsync(sim.TextPayload(CustomerB, "Qual o prazo de entrega?"), ct);
        // The worker was down for 25 hours: the answer is ready only after the service window closed.
        bot.Clock.Advance(TimeSpan.FromHours(25));
        var sendsBefore = graph.Requests.Count;
        await bot.PumpAsync(ct);
        var held = bot.Outbox.First(entry => entry.RecipientId == CustomerB && entry.Message.TemplateName is null);
        console.Line($"Reply to the customer          -> {held.Status} (held until {held.NextAttemptAt:yyyy-MM-dd HH:mm}Z), Graph sends: {graph.Requests.Count - sendsBefore} new");
        var sendsWhileHeld = graph.Requests.Count - sendsBefore;
        var conversation = bot.Conversations.First(c => c.ExternalConversationId == CustomerB);
        var outbox = bot.Services.GetRequiredService<IChannelOutboxStore>();
        await outbox.EnqueueAsync(
            new ChannelOutboxEnvelope(
                conversation.TenantId, conversation.Id, "whatsapp", BotHarness.PhoneNumberId, CustomerB,
                new OutboundChannelMessage(
                    "whatsapp", BotHarness.PhoneNumberId, CustomerB, string.Empty,
                    TemplateName: "atualizacao_pedido", TemplateLanguage: "pt_BR"),
                conversation.CustomerServiceWindowExpiresAt ?? DateTimeOffset.MinValue),
            bot.Clock.GetUtcNow(),
            ct);
        await bot.PumpAsync(ct);
        var sendsAfterTemplate = graph.Requests.Count - sendsBefore;
        var stillHeld = bot.Outbox.First(entry => entry.Id == held.Id).Status == OutboxEntryStatus.Pending;
        console.Line($"Approved template enqueued     -> paid, so it waits too: {sendsAfterTemplate} Graph sends, the free text is still {(stillHeld ? "held" : "released")}");
        report = report with
        {
            HeldStatus = held.Status.ToString(),
            SendsWhileHeld = sendsWhileHeld,
            SendsAfterTemplate = sendsAfterTemplate,
            HeldStillPending = stillHeld
        };

        console.Step("Handoff: the agent stops answering, a person replies, the customer hands back");
        await sim.PostSignedAsync(sim.TextPayload(CustomerA, "atendente"), ct);
        await bot.SettleAsync(ct);
        var handoffs = bot.Handoffs.Count;
        console.Line($"Customer writes 'atendente'    -> active handoffs: {handoffs}, runs: {bot.Model.RunCount}");
        var runsBefore = bot.Model.RunCount;
        await sim.PostSignedAsync(sim.TextPayload(CustomerA, "Preciso de ajuda com o meu pedido"), ct);
        await bot.SettleAsync(ct);
        var runsDuring = bot.Model.RunCount - runsBefore;
        console.Line($"Customer writes during handoff -> new runs: {runsDuring}");
        var sender = bot.Services.GetRequiredService<IChannelOutboundSender>();
        var human = await sender.SendAsync(
            new OutboundChannelMessage(
                "whatsapp", BotHarness.PhoneNumberId, CustomerA, "Aqui é a atendente. Já vou olhar o seu pedido."),
            ct);
        console.Line($"Human reply via IChannelOutboundSender  -> success: {human.IsSuccess}, sent as '{graph.Requests[^1].Type}'");
        var humanType = graph.Requests[^1].Type;
        runsBefore = bot.Model.RunCount;
        await sim.PostSignedAsync(sim.TextPayload(CustomerA, HandBackObserver.Command), ct);
        await bot.SettleAsync(ct);
        await sim.PostSignedAsync(sim.TextPayload(CustomerA, "Qual a política de troca?"), ct);
        await bot.SettleAsync(ct);
        var runsAfter = bot.Model.RunCount - runsBefore;
        console.Line($"Customer writes 'bot' and asks -> active handoffs: {bot.Handoffs.Count}, new runs: {runsAfter}");
        console.Line($"Reply: {graph.Requests[^1].Text}");
        report = report with
        {
            HandoffsAfterCommand = handoffs,
            RunsDuringHandoff = runsDuring,
            HumanReplyType = humanType,
            RunsAfterHandBack = runsAfter,
            HandoffsAfterHandBack = bot.Handoffs.Count
        };

        console.Step("A failing run and a timeout send the configured fallbacks");
        await sim.PostSignedAsync(sim.TextPayload(CustomerC, "FALHA"), ct);
        await bot.SettleAsync(ct);
        var failureReply = graph.Requests[^1].Text;
        console.Line($"Failing run                    -> {failureReply}");
        await sim.PostSignedAsync(sim.TextPayload(CustomerD, "DEMORA"), ct);
        await bot.SettleHangingRunAsync(ct);
        var timeoutReply = graph.Requests[^1].Text;
        console.Line($"Run over the {BotHarness.AgentRunTimeoutSeconds} s limit           -> {timeoutReply}");
        report = report with { FailureReply = failureReply, TimeoutReply = timeoutReply };

        console.Step("Where the requests went and what was logged");
        var hosts = graph.Requests.Select(request => request.Host).Distinct(StringComparer.Ordinal).ToArray();
        var paths = graph.Requests.Select(request => request.Path).Distinct(StringComparer.Ordinal).ToArray();
        console.Line($"Graph requests: {graph.Requests.Count}, all to the loopback fake ({hosts.Length} host), path shape {paths.Length} distinct");
        console.Line($"Every request carried a bearer token: {graph.Requests.All(request => request.HadBearerToken)} (the token itself is never recorded)");
        var texts = new List<string> { "horário", "prazo de entrega", "Preciso de ajuda", "FALHA", "DEMORA" };
        var logLines = bot.Logs.Lines;
        var leaked = logLines.Count(line =>
            Regex.IsMatch(line, @"55000000000\d\d")
            || texts.Any(text => line.Contains(text, StringComparison.OrdinalIgnoreCase))
            || bot.Secrets.Any(secret => line.Contains(secret, StringComparison.Ordinal)));
        console.Line($"Log lines containing message text, a phone number or a secret: {leaked}");
        report = report with
        {
            GraphHosts = hosts,
            AllGraphRequestsAuthenticated = graph.Requests.All(request => request.HadBearerToken),
            LeakedLogLines = leaked,
            LogLines = logLines.Count
        };

        console.Step("The agent asks a question and the customer answers with a number");
        // Asking needs lari.tools.execute for the run's user, which on this channel is the contact's number.
        await SampleAccess.SeedUserAsync(
            bot.Services, CustomerE, "customer-e@example.test", "Customer E", permissions: [LariPermissions.ToolsExecute], cancellationToken: ct);
        var runsBeforeQuestion = bot.Model.RunCount;
        await sim.PostSignedAsync(sim.TextPayload(CustomerE, "Quero um reembolso"), ct);
        await bot.SettleAsync(ct);
        var question = graph.Requests[^1].Text;
        console.Line(question);
        await sim.PostSignedAsync(sim.TextPayload(CustomerE, "2"), ct);
        await bot.SettleAsync(ct);
        var answer = graph.Requests[^1].Text;
        console.Line($"Customer writes '2'            -> {answer}");
        report = report with { QuestionText = question, AnswerReply = answer, RunsForQuestion = bot.Model.RunCount - runsBeforeQuestion };

        console.Result("report", report);
        return report;
    }
}
