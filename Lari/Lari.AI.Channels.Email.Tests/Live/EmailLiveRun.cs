using System.Net;
using Lari.AI.Channels.Domain;
using Lari.AI.Channels.Email.Application;
using Lari.AI.Channels.Email.Ports;
using Lari.AI.Channels.Ports;
using Lari.AI.LiveSuites;
using Lari.AI.Testing.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Channels.Email.Tests.Live;

/// <summary>Step names of the Email live suite.</summary>
internal static class EmailSteps
{
    public const string SendOne = "send-one";
    public const string SameKeyTwice = "same-key-twice";
    public const string UnverifiedSender = "unverified-sender";
    public const string BadKey = "bad-key";

    public static readonly string[] All = [SendOne, SameKeyTwice, UnverifiedSender, BadKey];

    /// <summary>Steps that can deliver nothing whatever the provider answers: <c>readonly</c> selects only these.</summary>
    public static readonly string[] Free = [BadKey];
}

/// <summary>The sender of one container built for the Email suite.</summary>
internal sealed class EmailClients(ServiceProvider provider, LiveHeaderLog headers) : IDisposable
{
    public ServiceProvider Provider => provider;

    public EmailChannelOutboundSender Sender { get; } = provider.GetServices<IChannelOutboundAdapter>().OfType<EmailChannelOutboundSender>().Single();

    public LiveHeaderLog Headers { get; } = headers;

    public void Dispose() => provider.Dispose();
}

/// <summary>
/// The configuration and shared state of one run of the Email live suite. The adapter does not use SendGrid's sandbox mode, so a
/// send is a real email: it goes only to the mailbox the operator names in <c>LARI_TEST_LIVE_EMAIL_TO</c>, only with
/// <c>LARI_TEST_LIVE_EMAIL_ALLOW_SEND=1</c> (checked in the test and again in the scenario), and a run accepts at most
/// <c>LARI_TEST_LIVE_EMAIL_MAX_MAILS</c> real mails (default 3: <c>send-one</c> sends one and <c>same-key-twice</c> two); the limit
/// counts the messages the provider accepted and refuses the next send before it leaves the process. The sender is built through
/// <c>AddEmail</c>, so the registered handler setup is part of what is verified.
/// </summary>
internal sealed class EmailLiveRun
{
    public const string DryBaseUrl = "https://" + EmailFakeApi.Host;
    public const string BadKey = "invalid-key-not-real-0123456789";
    public const string UnverifiedFrom = "l4ri-unverified-sender@live-test.invalid";
    public const int DefaultMaxActions = 6;
    public const int DefaultMaxMails = 3;

    private static readonly Lazy<EmailLiveRun> SharedRun = new(() => Create(Environment.GetEnvironmentVariable));

    private EmailLiveRun(LiveSuite suite, EmailFakeApi? fake)
    {
        Suite = suite;
        Fake = fake;
        Budget = new LiveActionBudget(suite, DefaultMaxActions);
        Report = new LiveReport(suite);
        Mails = new LiveAcceptedCounter(int.TryParse(suite.Variable("MAX_MAILS"), out var max) && max is > 0 and <= 20 ? max : DefaultMaxMails);
    }

    public static EmailLiveRun Shared => SharedRun.Value;

    public LiveSuite Suite { get; }

    public LiveActionBudget Budget { get; }

    public LiveReport Report { get; }

    public EmailFakeApi? Fake { get; }

    /// <summary>The real mails the provider accepted in this run and the cap.</summary>
    public LiveAcceptedCounter Mails { get; }

    public static EmailLiveRun Create(Func<string, string?> env)
    {
        var suite = LiveSuite.Create(
            "email", env, EmailSteps.All, EmailSteps.Free,
            dryDefaults: new Dictionary<string, string> { ["FROM"] = EmailFakeApi.VerifiedFrom, ["TO"] = EmailFakeApi.Recipient },
            secretSuffixes: ["API_KEY", "FROM", "TO"]);
        return new EmailLiveRun(suite, suite.DryRun ? new EmailFakeApi() : null);
    }

    public static EmailLiveRun Begin(string step, params string[] required)
    {
        var run = Shared;
        LiveXunit.Begin(run.Suite, step, 0m, ["FROM", "TO", .. required]);
        return run;
    }

    /// <summary>Builds the container of the Email module over the live or the fake upstream.</summary>
    public EmailClients Build(string? apiKey = null, string? from = null, LiveAcceptedCounter? counter = null)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Modules:email:ApiBaseUrl"] = Suite.BaseUrl("https://api.sendgrid.com", DryBaseUrl),
            ["Modules:email:ApiKey"] = apiKey ?? Suite.ApiKey,
            ["Modules:email:FromAddress"] = from ?? Suite.Variable("FROM"),
            ["Modules:email:FromName"] = "l4ri live contract check",
            ["Modules:email:DefaultSubject"] = "l4ri live contract check",
            ["Modules:email:RequestTimeoutSeconds"] = "30",
        }).Build();
        var log = new LiveHeaderLog();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddEmail(configuration);
        services.AddHttpClient<IEmailProviderClient, Lari.AI.Channels.Email.Infrastructure.SendGridEmailProviderClient>()
            .AddHttpMessageHandler(() => (counter ?? Mails).CreateHandler("/v3/mail/send"))
            .AddHttpMessageHandler(() => new LiveHeaderProbe(log));
        services.RouteLiveHttp(Suite, () => Fake!.Handler, Budget);
        return new EmailClients(services.BuildServiceProvider(), log);
    }

    private OutboundChannelMessage Message(string key)
        => new("email", "live-test", Suite.Variable("TO")!, $"l4ri live contract check {Guid.NewGuid():N}", IdempotencyKey: key);

    private static string Key() => $"l4ri-live-{Guid.NewGuid():N}";

    private void ObserveSend(LiveScenario s, string step, string what, OutboundSendResult r)
    {
        if (r.IsSuccess) Report.Observe(s, step, what, $"accepted; message_id_length={r.ExternalMessageId!.Length}");
        else Report.ObserveFailure(s, step, what, r.ErrorCode, r.ErrorDescription);
    }

    private void ObserveMails(LiveScenario s, string step, EmailClients c)
    {
        Report.Observe(s, step, "real_mails_accepted", $"{Mails.Accepted} of {Mails.Max} allowed in this run");
        Report.Observe(s, step, "http_statuses", string.Join(",", c.Headers.Statuses));
    }

    /// <summary>Sends one plain-text mail to the operator's mailbox and expects the provider to accept it with a message id header.</summary>
    public async Task SendsOnePlainTextMailAsync(LiveScenario s)
    {
        const string step = EmailSteps.SendOne;
        LiveSend.Enforce(Suite);
        using var c = Build();
        var result = await c.Sender.SendAsync(Message(Key()), s.Token);

        Assert.True(result.IsSuccess, $"The send was refused: {result.ErrorCode}.");
        Assert.False(string.IsNullOrWhiteSpace(result.ExternalMessageId));
        ObserveSend(s, step, "send", result);
        Report.Observe(s, step, "sender_verification", "the from address is a verified sender of the account (required by the provider)");
        ObserveMails(s, step, c);
    }

    /// <summary>Two sends with the same key: how many mails arrive in the test mailbox is the observation (SendGrid is not expected to deduplicate).</summary>
    public async Task SameKeyTwiceAsync(LiveScenario s)
    {
        const string step = EmailSteps.SameKeyTwice;
        LiveSend.Enforce(Suite);
        using var c = Build();
        var message = Message(Key());
        var first = await c.Sender.SendAsync(message, s.Token);
        Assert.True(first.IsSuccess, $"The first send was refused: {first.ErrorCode}.");
        ObserveSend(s, step, "first_send", first);

        var second = await c.Sender.SendAsync(message, s.Token);
        ObserveSend(s, step, "second_send_same_key", second);
        Report.Observe(s, step, "provider_answer_to_second_send", second.IsSuccess
            ? (second.ExternalMessageId == first.ExternalMessageId ? "accepted with the same message id" : "accepted with a different message id (a second mail is expected in the mailbox)")
            : "refused");
        Report.Observe(s, step, "check_the_mailbox", "count the mails with the subject 'l4ri live contract check' and write the number in the guide");
        ObserveMails(s, step, c);
    }

    /// <summary>A from address that is not a verified sender must be refused with a stable code and no key in the message; no mail is delivered.</summary>
    public async Task RejectsAnUnverifiedSenderAsync(LiveScenario s)
    {
        // The provider is expected to refuse it, but if it accepted the address a real mail would be sent, so it needs the same confirmation.
        LiveSend.Enforce(Suite);
        // A negative scenario has its own cap of one mail: the run cap may already be spent, and nothing is expected to be delivered.
        using var c = Build(from: UnverifiedFrom, counter: new LiveAcceptedCounter(1));
        var result = await c.Sender.SendAsync(Message(Key()), s.Token);

        Assert.False(result.IsSuccess);
        Assert.False(string.IsNullOrWhiteSpace(result.ErrorCode));
        Assert.DoesNotContain(Suite.ApiKey, result.ErrorDescription ?? string.Empty, StringComparison.Ordinal);
        ObserveSend(s, EmailSteps.UnverifiedSender, "unverified_sender_send", result);
        s.Note("key_not_in_message=true");
    }

    /// <summary>An invalid API key must be refused with a stable code and no key in the message; no mail is delivered.</summary>
    public async Task RejectsABadKeyAsync(LiveScenario s)
    {
        using var c = Build(apiKey: BadKey, counter: new LiveAcceptedCounter(1));
        var result = await c.Sender.SendAsync(Message(Key()), s.Token);

        Assert.False(result.IsSuccess);
        Assert.False(string.IsNullOrWhiteSpace(result.ErrorCode));
        Assert.DoesNotContain(BadKey, result.ErrorDescription ?? string.Empty, StringComparison.Ordinal);
        ObserveSend(s, EmailSteps.BadKey, "bad_key_send", result);
        s.Note("key_not_in_message=true");
    }
}

/// <summary>A local stand-in for the SendGrid Mail Send API: the adapter's own assumption of the wire shape (from its fake-handler tests), not a recording of the service.</summary>
internal sealed class EmailFakeApi
{
    public const string Host = "api.sendgrid.invalid";
    public const string VerifiedFrom = "l4ri-verified-sender@live-test.invalid";
    public const string Recipient = "l4ri-test-recipient@live-test.invalid";

    private readonly object _gate = new();
    private int _next;

    public EmailFakeApi()
    {
        Handler = new FakeHttpMessageHandler(Respond);
    }

    public FakeHttpMessageHandler Handler { get; }

    /// <summary>Mails the fake accepted.</summary>
    public int Accepted { get; private set; }

    private HttpResponseMessage Respond(HttpRequestMessage request)
    {
        if (request.RequestUri!.Host != Host) return HttpResponses.Json(HttpStatusCode.NotFound, "{}");
        if (request.Headers.Authorization?.Parameter != LiveSuite.FakeKey)
        {
            return HttpResponses.Json(HttpStatusCode.Unauthorized, """{"errors":[{"message":"The provided authorization grant is invalid, expired, or revoked","field":null,"help":null}]}""");
        }

        if (request.Method == HttpMethod.Post && request.RequestUri.AbsolutePath == "/v3/mail/send")
        {
            using var json = JsonDocumentOf(request);
            var from = json.RootElement.GetProperty("from").GetProperty("email").GetString();
            if (from != VerifiedFrom)
            {
                return HttpResponses.Json(HttpStatusCode.Forbidden, """{"errors":[{"message":"The from address does not match a verified Sender Identity.","field":"from","help":"dry run"}]}""");
            }

            int n;
            lock (_gate) { n = ++_next; Accepted++; }
            var response = HttpResponses.Status(HttpStatusCode.Accepted);
            response.Headers.Add("X-Message-Id", $"dry-message-id-{n:D4}");
            return response;
        }

        return HttpResponses.Json(HttpStatusCode.NotFound, "{}");
    }

    private static System.Text.Json.JsonDocument JsonDocumentOf(HttpRequestMessage request)
        => System.Text.Json.JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
}
