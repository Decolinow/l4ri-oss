using Lari.Samples.Common;
using Lari.Samples.WhatsAppBot;

namespace Lari.Samples.WhatsAppBot.Tests;

/// <summary>Runs the whole offline conversation once and asserts the eight acceptance criteria on what it observed.</summary>
public sealed class WhatsAppBotScenarioFixture : IAsyncLifetime
{
    public BotReport Report { get; private set; } = new();

    public string Output { get; private set; } = string.Empty;

    public async ValueTask InitializeAsync()
    {
        var writer = new StringWriter();
        await using var bot = await BotHarness.StartAsync(TestContext.Current.CancellationToken);
        Report = await BotScenario.RunAsync(bot, new SampleConsole([], writer), TestContext.Current.CancellationToken);
        Output = writer.ToString();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

public sealed class WhatsAppBotTests(WhatsAppBotScenarioFixture fixture) : IClassFixture<WhatsAppBotScenarioFixture>
{
    private BotReport Report => fixture.Report;

    [Fact(Timeout = 120000)]
    public void Verification_succeeds_with_the_token_and_fails_without_it()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        Assert.Equal(200, Report.VerifyStatus);
        Assert.Equal("challenge-1234", Report.VerifyBody);
        Assert.Equal(401, Report.VerifyWrongTokenStatus);
    }

    [Fact(Timeout = 120000)]
    public void An_unsigned_or_wrongly_signed_body_returns_401_and_runs_nothing()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        Assert.Equal(401, Report.UnsignedStatus);
        Assert.Equal(401, Report.BadSignatureStatus);
        Assert.Equal((0, 0), Report.AfterRejected);
    }

    [Fact(Timeout = 120000)]
    public void A_signed_message_produces_one_run_and_one_send()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        Assert.Equal((1, 1), Report.AfterFirstMessage);
    }

    [Fact(Timeout = 120000)]
    public void A_burst_is_one_run_and_a_repeated_event_id_is_none()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        Assert.Equal((1, 1), Report.AfterDuplicate);
        Assert.Equal((2, 2), Report.AfterBurst);
    }

    [Fact(Timeout = 120000)]
    public void Status_webhooks_never_move_an_outbox_entry_backwards()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        Assert.Equal(["Sent", "Delivered", "Read", "Read"], Report.StatusProgression);
    }

    [Fact(Timeout = 120000)]
    public void Outside_the_window_free_text_and_a_paid_template_are_held()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        Assert.Equal("Pending", Report.HeldStatus);
        Assert.Equal(0, Report.SendsWhileHeld);
        Assert.Equal(0, Report.SendsAfterTemplate);
        Assert.True(Report.HeldStillPending);
    }

    [Fact(Timeout = 120000)]
    public void After_the_handoff_command_no_run_starts_until_the_customer_hands_back()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        Assert.Equal(1, Report.HandoffsAfterCommand);
        Assert.Equal(0, Report.RunsDuringHandoff);
        Assert.Equal("text", Report.HumanReplyType);
        Assert.Equal(2, Report.RunsAfterHandBack);
        Assert.Equal(0, Report.HandoffsAfterHandBack);
    }

    [Fact(Timeout = 120000)]
    public void A_failing_run_and_a_timeout_send_the_configured_fallbacks()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        Assert.StartsWith("Não consegui processar", Report.FailureReply, StringComparison.Ordinal);
        Assert.StartsWith("O agente não respondeu a tempo", Report.TimeoutReply, StringComparison.Ordinal);
    }

    [Fact(Timeout = 120000)]
    public void No_message_text_phone_number_or_secret_reaches_the_logs_and_the_graph_calls_go_to_the_loopback_fake()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        Assert.Equal(0, Report.LeakedLogLines);
        Assert.True(Report.LogLines > 0, "The capture must have seen log lines, or the check above proves nothing.");
        var host = Assert.Single(Report.GraphHosts);
        Assert.StartsWith("127.0.0.1:", host, StringComparison.Ordinal);
        Assert.True(Report.AllGraphRequestsAuthenticated);
    }

    [Fact(Timeout = 120000)]
    public void A_question_is_sent_with_previews_and_a_number_answers_it()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        Assert.Contains("1) Cartão", Report.QuestionText, StringComparison.Ordinal);
        Assert.Contains("```\nPrazo: na hora\n```", Report.QuestionText, StringComparison.Ordinal);
        Assert.Equal("Certo, vou registrar o reembolso em vale-compra.", Report.AnswerReply);
        Assert.Equal(1, Report.RunsForQuestion);
    }

    [Fact(Timeout = 120000)]
    public void The_printed_output_has_the_stable_lines()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var output = fixture.Output;
        Assert.StartsWith("== Step 1: Webhook verification and signatures", output.TrimStart(), StringComparison.Ordinal);
        Assert.Contains("POST without a signature       -> 401", output, StringComparison.Ordinal);
        Assert.Contains("After the window               -> runs: 1, Graph sends: 1", output, StringComparison.Ordinal);
        Assert.Contains("sent (late, after read)  Read", output, StringComparison.Ordinal);
        Assert.Contains("active handoffs: 1, runs: 3", output, StringComparison.Ordinal);
        Assert.DoesNotContain("5500000000", output, StringComparison.Ordinal);
    }

    [Fact(Timeout = 120000)]
    public async Task Two_offline_runs_print_the_same_lines()
    {
        var first = new StringWriter();
        var second = new StringWriter();

        Assert.Equal(0, await WhatsAppBotApp.RunAsync([], first, SampleMode.Offline, TestContext.Current.CancellationToken));
        Assert.Equal(0, await WhatsAppBotApp.RunAsync([], second, SampleMode.Offline, TestContext.Current.CancellationToken));

        Assert.Equal(first.ToString(), second.ToString());
        Assert.StartsWith("LARI sample: WhatsApp support bot with human handoff", first.ToString(), StringComparison.Ordinal);
    }

    [Fact(Timeout = 120000)]
    public async Task Real_mode_without_the_cost_confirmation_refuses_to_start()
    {
        var writer = new StringWriter();

        var code = await WhatsAppBotApp.RunAsync(
            [], writer, new SampleMode(SampleRunMode.Real, CostConfirmed: false), TestContext.Current.CancellationToken);

        Assert.Equal(2, code);
        Assert.Contains(SampleMode.ConfirmCostVariable, writer.ToString(), StringComparison.Ordinal);
    }
}
