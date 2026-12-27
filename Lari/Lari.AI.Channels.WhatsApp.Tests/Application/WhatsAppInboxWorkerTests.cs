using System.Net;
using System.Text;
using Lari.AI.Channels.Domain;
using Lari.AI.Channels.Ports;
using Lari.AI.Channels.WhatsApp.Application;
using Lari.AI.Channels.WhatsApp.Configuration;
using Lari.AI.Channels.WhatsApp.Domain;
using Lari.AI.Channels.WhatsApp.Infrastructure;
using Lari.AI.Channels.WhatsApp.Tests.Application.Fakes;
using Lari.AI.Channels.WhatsApp.Tests.Infrastructure;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Runs.Domain;
using Xunit;

namespace Lari.AI.Channels.WhatsApp.Tests.Application;

public sealed class WhatsAppInboxWorkerTests
{
    private static readonly DateTimeOffset Now = TestFixtures.Now;

    private static readonly Guid RouterAgentId = Guid.NewGuid();

    [Fact]
    public async Task ProcessInboxAsync_RunsAgentAndEnqueuesOutput()
    {
        var harness = Create();
        await SeedAsync(
            harness.Inbox,
            Payload("1234", "15551234567", "wamid.HBgN", "Hello there", 1720000000));

        var processed = await harness.Worker.ProcessInboxAsync(10, CancellationToken.None);

        Assert.Equal(1, processed);
        Assert.Empty(await harness.Inbox.GetUnprocessedAsync(10, 3, CancellationToken.None));

        var entry = Assert.Single(harness.Outbox.All);
        Assert.Equal("Hi, how can I help?", entry.Message.Text);
        Assert.Equal("15551234567", entry.RecipientId);
        Assert.Equal("wamid.HBgN", entry.ReplyToExternalMessageId);
        Assert.Equal(
            DateTimeOffset.FromUnixTimeSeconds(1720000000).AddHours(24),
            entry.WindowExpiresAt);

        var request = harness.Agent.LastRequest;
        Assert.NotNull(request);
        Assert.Equal(new AgentId(RouterAgentId), request.AgentId);
        Assert.Equal("Hello there", request.Input);
        Assert.Equal("tenant-1", request.TenantId);
        Assert.Equal("15551234567", request.UserId);
        Assert.NotNull(request.SessionId);
        Assert.NotNull(request.RunId);
    }

    [Fact]
    public async Task ProcessInboxAsync_SuspendedTenant_RunsNoAgentAndSendsNothing()
    {
        var observer = new RecordingActivityObserver();
        var harness = Create(activityObserver: observer, tenants: new StatusTenantStore(Lari.AI.Core.Identity.Domain.TenantStatus.Suspended));
        await SeedAsync(harness.Inbox, Payload("1234", "15551234567", "wamid.stopped", "Hello", 1720000000));

        var processed = await harness.Worker.ProcessInboxAsync(10, CancellationToken.None);

        Assert.Equal(1, processed);
        Assert.Null(harness.Agent.LastRequest);
        Assert.Empty(harness.Outbox.All);
        Assert.Empty(observer.Observations);
        Assert.Empty(await harness.Inbox.GetUnprocessedAsync(10, 3, CancellationToken.None));
    }

    [Fact]
    public async Task ProcessInboxAsync_EmitsInboundActivityObservation()
    {
        var observer = new RecordingActivityObserver();
        var harness = Create(activityObserver: observer);
        await SeedAsync(
            harness.Inbox,
            Payload("1234", "15551234567", "wamid.activity", "Hello activity", 1720000000));

        await harness.Worker.ProcessInboxAsync(10, CancellationToken.None);

        var observation = Assert.Single(observer.Observations);
        Assert.Equal("tenant-1", observation.TenantId);
        Assert.Equal("whatsapp", observation.Channel);
        Assert.Equal("1234", observation.ChannelAccountId);
        Assert.Equal("wamid.activity", observation.ExternalMessageId);
        Assert.Equal("15551234567", observation.PeerId);
        Assert.Equal("Hello activity", observation.Text);
        Assert.True(observation.IsInbound);
    }

    [Fact]
    public async Task ProcessInboxAsync_DuplicateMessageEvent_ProcessedOnce()
    {
        var harness = Create(run: (_, __) => FakeAgentRuntime.Output("Reply"));
        var first = Payload("1234", "15551234567", "wamid.dup", "Hello", 1720000000);
        var second = Payload("1234", "15551234567", "wamid.dup", "Hello", 1720000001);
        await SeedAsync(harness.Inbox, first);
        await SeedAsync(harness.Inbox, second);

        await harness.Worker.ProcessInboxAsync(10, CancellationToken.None);
        await harness.Worker.ProcessInboxAsync(10, CancellationToken.None);

        Assert.Single(harness.Outbox.All);
        Assert.Equal("Reply", Assert.Single(harness.Outbox.All).Message.Text);
    }

    [Fact]
    public async Task ProcessInboxAsync_StatusUpdate_AppliesToOutbox()
    {
        var harness = Create();
        var id = await harness.Outbox.EnqueueAsync(TestFixtures.Envelope(), Now, CancellationToken.None);
        await harness.Outbox.MarkSendingAsync(id, CancellationToken.None);
        await harness.Outbox.MarkAcceptedAsync(id, "wamid.out", Now, CancellationToken.None);

        await SeedAsync(harness.Inbox, StatusPayload("wamid.out", "delivered"));

        var processed = await harness.Worker.ProcessInboxAsync(10, CancellationToken.None);

        Assert.Equal(1, processed);
        Assert.Null(harness.Agent.LastRequest);
        Assert.Equal(
            OutboxEntryStatus.Delivered,
            (await harness.Outbox.GetByIdAsync(id, CancellationToken.None))!.Status);
    }

    [Fact]
    public async Task ProcessInboxAsync_DuplicateStatusEvent_IsDeduplicated()
    {
        var harness = Create();
        var id = await harness.Outbox.EnqueueAsync(TestFixtures.Envelope(), Now, CancellationToken.None);
        await harness.Outbox.MarkSendingAsync(id, CancellationToken.None);
        await harness.Outbox.MarkAcceptedAsync(id, "wamid.out", Now, CancellationToken.None);

        await SeedAsync(harness.Inbox, StatusPayload("wamid.out", "delivered", entryId: "WABA"));
        await SeedAsync(harness.Inbox, StatusPayload("wamid.out", "delivered", entryId: "WABA-2"));

        var first = await harness.Worker.ProcessInboxAsync(10, CancellationToken.None);
        var second = await harness.Worker.ProcessInboxAsync(10, CancellationToken.None);

        Assert.Equal(2, first);
        Assert.Equal(0, second);
        Assert.Null(harness.Agent.LastRequest);
        Assert.Equal(
            OutboxEntryStatus.Delivered,
            (await harness.Outbox.GetByIdAsync(id, CancellationToken.None))!.Status);
        Assert.Empty(await harness.Inbox.GetUnprocessedAsync(10, 3, CancellationToken.None));
    }

    [Fact]
    public async Task ProcessInboxAsync_AgentProducesNoOutput_DoesNotEnqueue()
    {
        var harness = Create(run: (_, __) => FakeAgentRuntime.NoOutput());
        await SeedAsync(harness.Inbox, Payload("1234", "15551234567", "wamid.HBgN", "Hello", 1720000000));

        var processed = await harness.Worker.ProcessInboxAsync(10, CancellationToken.None);

        Assert.Equal(1, processed);
        Assert.Empty(harness.Outbox.All);
        Assert.Empty(await harness.Inbox.GetUnprocessedAsync(10, 3, CancellationToken.None));
    }

    [Fact]
    public async Task ProcessInboxAsync_MultipleMessages_OrderedByTimestampAndJoined()
    {
        var harness = Create();
        var payload = """
        {
          "object": "whatsapp_business_account",
          "entry": [
            {
              "id": "WABA",
              "changes": [
                {
                  "field": "messages",
                  "value": {
                    "metadata": { "phone_number_id": "1234" },
                    "messages": [
                      { "from": "15551234567", "id": "wamid.late", "timestamp": "200", "type": "text", "text": { "body": "second" } },
                      { "from": "15551234567", "id": "wamid.early", "timestamp": "100", "type": "text", "text": { "body": "first" } }
                    ]
                  }
                }
              ]
            }
          ]
        }
        """;
        await SeedAsync(harness.Inbox, payload);

        await harness.Worker.ProcessInboxAsync(10, CancellationToken.None);

        Assert.Equal("first\nsecond", harness.Agent.LastRequest!.Input);
        var entry = Assert.Single(harness.Outbox.All);
        Assert.Equal("wamid.early", entry.ReplyToExternalMessageId);
    }

    [Fact]
    public async Task ProcessInboxAsync_LongOutput_SplitIntoMultipleEntries()
    {
        var longOutput = new string('x', 9000);
        var harness = Create(run: (_, __) => FakeAgentRuntime.Output(longOutput));
        await SeedAsync(harness.Inbox, Payload("1234", "15551234567", "wamid.HBgN", "Hello", 1720000000));

        await harness.Worker.ProcessInboxAsync(10, CancellationToken.None);

        var entries = harness.Outbox.All.ToArray();
        Assert.Equal(3, entries.Length);
        Assert.All(entries, entry => Assert.True(entry.Message.Text.Length <= 4000));
        Assert.Equal(longOutput, string.Concat(entries.Select(e => e.Message.Text)));
    }

    [Fact]
    public async Task ProcessInboxAsync_RouterNotConfigured_TellsTheSenderInsteadOfStayingSilent()
    {
        var harness = Create(routerAgentId: null);
        await SeedAsync(harness.Inbox, Payload("1234", "15551234567", "wamid.HBgN", "Hello", 1720000000));

        var processed = await harness.Worker.ProcessInboxAsync(10, CancellationToken.None);

        Assert.Equal(1, processed);
        Assert.Null(harness.Agent.LastRequest);
        Assert.Equal(harness.Options.AgentFailureMessage, Assert.Single(harness.Outbox.All).Message.Text);
        Assert.Empty(await harness.Inbox.GetUnprocessedAsync(10, 3, CancellationToken.None));
    }

    [Fact]
    public async Task ProcessInboxAsync_NormalizeThrows_RetriesThenExcludesAfterMaxAttempts()
    {
        var normalizer = new ThrowingNormalizer();
        var harness = Create(normalizer: normalizer);
        await SeedAsync(harness.Inbox, Payload("1234", "15551234567", "wamid.malformed", "Hello", 1720000000));

        // Each batch re-claims the malformed payload (Phase 1 catch marks it
        // failed, never processed), and it is excluded once attempts reach
        // InboxMaxAttempts so it stops blocking the batch.
        var first = await harness.Worker.ProcessInboxAsync(10, CancellationToken.None);
        var second = await harness.Worker.ProcessInboxAsync(10, CancellationToken.None);
        var third = await harness.Worker.ProcessInboxAsync(10, CancellationToken.None);
        var fourth = await harness.Worker.ProcessInboxAsync(10, CancellationToken.None);

        Assert.Equal(1, first);
        Assert.Equal(1, second);
        Assert.Equal(1, third);
        Assert.Equal(0, fourth);
        Assert.Equal(3, normalizer.CallCount);
        Assert.Null(harness.Agent.LastRequest);
        Assert.Empty(harness.Outbox.All);
        Assert.Single(harness.Inbox.All);
    }

    [Fact]
    public async Task ProcessInboxAsync_TransientAgentFailure_RetriesInsteadOfDroppingMessage()
    {
        var attempts = 0;
        var harness = Create(RouterAgentId, (_, __) =>
        {
            if (Interlocked.Increment(ref attempts) == 1)
            {
                throw new InvalidOperationException("Transient runtime failure.");
            }

            return FakeAgentRuntime.Output("Recovered reply");
        });

        await SeedAsync(harness.Inbox, Payload("1234", "15551234567", "wamid.fragile", "Hello", 1720000000));

        var processed = await harness.Worker.ProcessInboxAsync(10, CancellationToken.None);

        Assert.Equal(1, processed);
        Assert.Empty(harness.Outbox.All);

        // The message event was not committed, so the retry re-runs the agent
        // instead of permanently dropping the customer's message.
        processed = await harness.Worker.ProcessInboxAsync(10, CancellationToken.None);

        Assert.Equal(1, processed);
        Assert.Equal(2, attempts);
        var entry = Assert.Single(harness.Outbox.All);
        Assert.Equal("Recovered reply", entry.Message.Text);
        Assert.Empty(await harness.Inbox.GetUnprocessedAsync(10, 3, CancellationToken.None));
    }

    [Fact]
    public async Task ProcessInboxAsync_PayloadWithoutMessages_DoesNotRunAgent()
    {
        var harness = Create();
        await SeedAsync(harness.Inbox, """{"object":"other"}""");

        await harness.Worker.ProcessInboxAsync(10, CancellationToken.None);

        Assert.Null(harness.Agent.LastRequest);
        Assert.Empty(harness.Outbox.All);
        Assert.Empty(await harness.Inbox.GetUnprocessedAsync(10, 3, CancellationToken.None));
    }

    [Theory]
    [InlineData("agente")]
    [InlineData("AGENTE")]
    [InlineData("  atendente  ")]
    public async Task ProcessInboxAsync_HandoffCommand_RequestsHandoffAndDoesNotRunAgent(string command)
    {
        var harness = Create();
        await SeedAsync(harness.Inbox, Payload("1234", "15551234567", "wamid.handoff", command, 1720000000));

        var processed = await harness.Worker.ProcessInboxAsync(10, CancellationToken.None);

        Assert.Equal(1, processed);
        Assert.Null(harness.Agent.LastRequest);
        Assert.Empty(harness.Outbox.All);
        var handoff = Assert.Single(harness.Handoff.Active);
        Assert.Equal("user-requested", handoff.Reason.Split(':')[0]);
        Assert.Empty(await harness.Inbox.GetUnprocessedAsync(10, 3, CancellationToken.None));
    }

    [Fact]
    public async Task ProcessInboxAsync_HumanModeConversation_DoesNotRunAgent()
    {
        var harness = Create();
        await SeedAsync(harness.Inbox, Payload("1234", "15551234567", "wamid.handoff", "agente", 1720000000));
        await SeedAsync(harness.Inbox, Payload("1234", "15551234567", "wamid.followup", "Hello?", 1720000001));

        var processed = await harness.Worker.ProcessInboxAsync(10, CancellationToken.None);

        Assert.Equal(2, processed);
        Assert.Null(harness.Agent.LastRequest);
        Assert.Empty(harness.Outbox.All);
    }

    [Fact]
    public async Task ProcessInboxAsync_AfterResumeAutomation_RunsAgentAgain()
    {
        var harness = Create();
        await SeedAsync(harness.Inbox, Payload("1234", "15551234567", "wamid.handoff", "agente", 1720000000));
        await harness.Worker.ProcessInboxAsync(10, CancellationToken.None);

        var conversationId = Assert.Single(harness.Handoff.Active).ConversationId;
        await harness.Handoff.ResumeAutomationAsync(conversationId, CancellationToken.None);

        await SeedAsync(harness.Inbox, Payload("1234", "15551234567", "wamid.resume", "Hello", 1720000002));
        await harness.Worker.ProcessInboxAsync(10, CancellationToken.None);

        Assert.NotNull(harness.Agent.LastRequest);
        Assert.Single(harness.Outbox.All);
    }

    [Fact]
    public async Task ProcessInboxAsync_ThreeQuickMessages_ProduceSingleRun()
    {
        var harness = Create(run: (_, __) => FakeAgentRuntime.Output("Reply"));
        var t0 = Now.ToUnixTimeSeconds();

        await SeedAsync(harness.Inbox, Payload("1234", "15551234567", "wamid.a", "Olá", t0));
        await SeedAsync(harness.Inbox, Payload("1234", "15551234567", "wamid.b", "Preciso de ajuda", t0 + 1));
        await SeedAsync(harness.Inbox, Payload("1234", "15551234567", "wamid.c", "Com minha fatura", t0 + 2));

        var processed = await harness.Worker.ProcessInboxAsync(10, CancellationToken.None);

        Assert.Equal(0, processed);
        Assert.Null(harness.Agent.LastRequest);
        Assert.Empty(harness.Outbox.All);
        Assert.Equal(3, harness.Inbox.All.Count);

        harness.Clock.Advance(TimeSpan.FromSeconds(5));

        processed = await harness.Worker.ProcessInboxAsync(10, CancellationToken.None);

        Assert.Equal(3, processed);
        Assert.Equal("Olá\nPreciso de ajuda\nCom minha fatura", harness.Agent.LastRequest!.Input);
        var entry = Assert.Single(harness.Outbox.All);
        Assert.Equal("wamid.a", entry.ReplyToExternalMessageId);
    }

    [Fact]
    public async Task ProcessInboxAsync_InteractiveMessage_BypassesDebounce()
    {
        var harness = Create();
        var t0 = Now.ToUnixTimeSeconds();

        await SeedAsync(harness.Inbox, Payload("1234", "15551234567", "wamid.t", "Olá", t0));
        await SeedAsync(harness.Inbox, InteractivePayload("1234", "15551234567", "wamid.i", t0 + 1));

        var processed = await harness.Worker.ProcessInboxAsync(10, CancellationToken.None);

        Assert.Equal(2, processed);
        Assert.NotNull(harness.Agent.LastRequest);
        // The title of the tapped button is what the person answered, so the agent reads it with the text.
        Assert.Equal("Olá\nSim", harness.Agent.LastRequest!.Input);
        Assert.Single(harness.Outbox.All);
    }

    [Fact]
    public async Task ProcessInboxAsync_ImageMessage_DownloadsAndStoresMedia()
    {
        var handler = new StubHttpMessageHandler(async request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/media-9", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{"url":"https://graph.facebook.com/v23.0/dl/abc","mime_type":"image/jpeg","file_size":1234,"id":"media-9"}""",
                        Encoding.UTF8,
                        "application/json"),
                };
            }

            if (request.RequestUri!.AbsolutePath == "/v23.0/dl/abc")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(Encoding.UTF8.GetBytes("fake-image-bytes")),
                };
            }

            throw new InvalidOperationException($"Unexpected request: {request.RequestUri}");
        });

        var harness = Create(RouterAgentId, mediaHandler: handler);
        await SeedAsync(harness.Inbox, ImagePayload("1234", "15551234567", "wamid.img", 1720000000));

        var processed = await harness.Worker.ProcessInboxAsync(10, CancellationToken.None);

        Assert.Equal(1, processed);
        Assert.Empty(await harness.Inbox.GetUnprocessedAsync(10, 3, CancellationToken.None));
        Assert.Null(harness.Agent.LastRequest);
        Assert.Equal("Recebi o arquivo. Escreva o que você quer que eu faça com ele.", Assert.Single(harness.Outbox.All).Message.Text);

        var stored = Assert.Single(harness.MediaStorage.All);
        Assert.Equal("image/jpeg", stored.ContentType);
        Assert.Equal("fake-image-bytes", Encoding.UTF8.GetString(stored.Content));
    }

    [Fact]
    public async Task ProcessInboxAsync_DelegatedAndRepeatedText_IsAnsweredOnce()
    {
        const string refusal = "Nao posso publicar por aqui. Publique pela tela de publicacoes do console.";
        var harness = Create((_, __) => Refused());
        await SeedAsync(harness.Inbox, Payload("1234", "15551234567", "wamid.pub", "Publique", 1720000000));

        await harness.Worker.ProcessInboxAsync(10, CancellationToken.None);

        Assert.Equal(refusal, Assert.Single(harness.Outbox.All).Message.Text);

        static async IAsyncEnumerable<AgentRunEvent> Refused()
        {
            await Task.Yield();
            yield return new AgentRunEvent(AgentRunEventType.OutputDeltaProduced, refusal, Now)
            {
                SourceRunId = new AgentRunId(Guid.CreateVersion7())
            };
            yield return new AgentRunEvent(AgentRunEventType.OutputDeltaProduced, $"{refusal}\n\n{refusal}", Now);
            yield return new AgentRunEvent(AgentRunEventType.RunCompleted, "done", Now);
        }
    }

    [Fact]
    public async Task ProcessInboxAsync_TextWithImage_AgentInputReferencesStoredMedia()
    {
        var handler = new StubHttpMessageHandler(async request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/media-9", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{"url":"https://graph.facebook.com/v23.0/dl/abc","mime_type":"image/jpeg","file_size":1234,"id":"media-9"}""",
                        Encoding.UTF8,
                        "application/json"),
                };
            }

            if (request.RequestUri!.AbsolutePath == "/v23.0/dl/abc")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(Encoding.UTF8.GetBytes("fake-image-bytes")),
                };
            }

            throw new InvalidOperationException($"Unexpected request: {request.RequestUri}");
        });

        var harness = Create(RouterAgentId, (_, __) => FakeAgentRuntime.Output("Obrigado!"), handler);
        var payload = """
        {
          "object": "whatsapp_business_account",
          "entry": [
            {
              "id": "WABA",
              "changes": [
                {
                  "field": "messages",
                  "value": {
                    "metadata": { "phone_number_id": "1234" },
                    "messages": [
                      { "from": "15551234567", "id": "wamid.txt", "timestamp": "100", "type": "text", "text": { "body": "Veja a foto" } },
                      { "from": "15551234567", "id": "wamid.img", "timestamp": "101", "type": "image", "image": { "id": "media-9", "mime_type": "image/jpeg", "sha256": "abc" } }
                    ]
                  }
                }
              ]
            }
          ]
        }
        """;
        await SeedAsync(harness.Inbox, payload);

        var processed = await harness.Worker.ProcessInboxAsync(10, CancellationToken.None);

        Assert.Equal(1, processed);
        var input = harness.Agent.LastRequest!.Input;
        Assert.Contains("Veja a foto", input);
        Assert.Contains("lari-media:", input);
        Assert.DoesNotContain("media-9", input);
        Assert.Equal("fake-image-bytes", Encoding.UTF8.GetString(Assert.Single(harness.MediaStorage.All).Content));
        Assert.Single(harness.Outbox.All);
    }

    [Fact]
    public async Task ProcessInboxAsync_MessageDuringActiveRun_WaitsAndIsNotLost()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runCount = 0;

        var harness = Create(RouterAgentId, (_, __) => RunWithGate());

        async IAsyncEnumerable<AgentRunEvent> RunWithGate()
        {
            Interlocked.Increment(ref runCount);
            started.TrySetResult();
            yield return new AgentRunEvent(AgentRunEventType.OutputDeltaProduced, "A", Now);
            await gate.Task;
            yield return new AgentRunEvent(AgentRunEventType.RunCompleted, "done", Now);
        }

        await SeedAsync(harness.Inbox, Payload("1234", "15551234567", "wamid.1", "Hello", 1720000000));

        var processing = harness.Worker.ProcessInboxAsync(10, CancellationToken.None);
        await started.Task;

        await SeedAsync(harness.Inbox, Payload("1234", "15551234567", "wamid.2", "follow-up", 1720000001));

        gate.SetResult();
        await processing;

        Assert.Equal(1, runCount);
        Assert.Single(harness.Outbox.All);

        var processed = await harness.Worker.ProcessInboxAsync(10, CancellationToken.None);

        Assert.Equal(1, processed);
        Assert.Equal(2, runCount);
        Assert.Equal("follow-up", harness.Agent.LastRequest!.Input);
        Assert.Equal(2, harness.Outbox.All.Count);
    }

    [Fact]
    public async Task ProcessInboxAsync_AgentRunTimesOut_EnqueuesTimeoutFallback()
    {
        var harness = Create(run: (_, token) => SlowRun(token));
        await SeedAsync(harness.Inbox, Payload("1234", "15551234567", "wamid.timeout", "Hello", 1720000000));

        var processing = harness.Worker.ProcessInboxAsync(10, CancellationToken.None);
        harness.Clock.Advance(harness.Options.AgentRunTimeout + TimeSpan.FromSeconds(1));
        var processed = await processing;

        Assert.Equal(1, processed);
        var entry = Assert.Single(harness.Outbox.All);
        Assert.Equal(harness.Options.AgentTimeoutMessage, entry.Message.Text);
    }

    [Fact]
    public async Task ProcessInboxAsync_RunIgnoresTimeout_EnqueuesFallbackNotPartialOutput()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var harness = Create(RouterAgentId, (_, __) => StreamPastTimeout());

        async IAsyncEnumerable<AgentRunEvent> StreamPastTimeout()
        {
            started.TrySetResult();
            yield return new AgentRunEvent(AgentRunEventType.OutputDeltaProduced, "partial-output", Now);
            await gate.Task;
            yield return new AgentRunEvent(AgentRunEventType.OutputDeltaProduced, "more", Now);
            yield return new AgentRunEvent(AgentRunEventType.RunCompleted, "done", Now);
        }

        await SeedAsync(harness.Inbox, Payload("1234", "15551234567", "wamid.w4", "Hello", 1720000000));

        var processing = harness.Worker.ProcessInboxAsync(10, CancellationToken.None);
        await started.Task;

        harness.Clock.Advance(harness.Options.AgentRunTimeout + TimeSpan.FromSeconds(1));
        gate.SetResult();

        var processed = await processing;

        Assert.Equal(1, processed);
        var entry = Assert.Single(harness.Outbox.All);
        Assert.Equal(harness.Options.AgentTimeoutMessage, entry.Message.Text);
        Assert.DoesNotContain("partial-output", entry.Message.Text);
    }

    [Fact]
    public async Task ProcessInboxAsync_MidBatchCancellation_ReleasesInFlightClaims()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var harness = Create(RouterAgentId, (_, __) => SuspendThenEnd());

        async IAsyncEnumerable<AgentRunEvent> SuspendThenEnd()
        {
            started.TrySetResult();
            yield return new AgentRunEvent(AgentRunEventType.OutputDeltaProduced, "partial", Now);
            await gate.Task;
            yield return new AgentRunEvent(AgentRunEventType.RunCompleted, "done", Now);
        }

        await SeedAsync(harness.Inbox, Payload("1234", "15551234567", "wamid.w5", "Hello", 1720000000));

        using var cts = new CancellationTokenSource();
        var processing = harness.Worker.ProcessInboxAsync(10, cts.Token);
        await started.Task;

        cts.Cancel();
        gate.SetResult();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => processing);

        // The in-flight claim was released by the finally block: the payload is
        // eligible again instead of stranded until a host restart.
        var unprocessed = await harness.Inbox.GetUnprocessedAsync(10, 3, CancellationToken.None);
        Assert.Single(unprocessed);
    }

    [Fact]
    public async Task ProcessInboxAsync_RunFailed_EnqueuesFailureFallback()
    {
        var harness = Create(run: (_, __) => FakeAgentRuntime.Failed("Model exploded."));
        await SeedAsync(harness.Inbox, Payload("1234", "15551234567", "wamid.fail", "Hello", 1720000000));

        var processed = await harness.Worker.ProcessInboxAsync(10, CancellationToken.None);

        Assert.Equal(1, processed);
        var entry = Assert.Single(harness.Outbox.All);
        Assert.Equal(harness.Options.AgentFailureMessage, entry.Message.Text);
    }

    [Fact]
    public async Task ProcessInboxAsync_ContextLimitExceeded_EnqueuesFailureFallback()
    {
        var harness = Create(run: (_, __) => FakeAgentRuntime.ContextLimitExceeded("The model context limit was exceeded."));
        await SeedAsync(harness.Inbox, Payload("1234", "15551234567", "wamid.context-limit", "Hello", 1720000000));

        var processed = await harness.Worker.ProcessInboxAsync(10, CancellationToken.None);

        Assert.Equal(1, processed);
        var entry = Assert.Single(harness.Outbox.All);
        Assert.Equal(harness.Options.AgentFailureMessage, entry.Message.Text);
    }

    [Fact]
    public async Task ProcessInboxAsync_ToolCallErrorWithoutOutput_EnqueuesFailureFallback()
    {
        var harness = Create(run: (_, __) => FakeAgentRuntime.ToolError());
        await SeedAsync(harness.Inbox, Payload("1234", "15551234567", "wamid.tool", "Hello", 1720000000));

        var processed = await harness.Worker.ProcessInboxAsync(10, CancellationToken.None);

        Assert.Equal(1, processed);
        var entry = Assert.Single(harness.Outbox.All);
        Assert.Equal(harness.Options.AgentFailureMessage, entry.Message.Text);
    }

    [Fact]
    public async Task ProcessInboxAsync_ToolCallErrorWithOutput_EnqueuesAgentOutput()
    {
        var harness = Create(run: (_, __) => FakeAgentRuntime.ToolErrorWithOutput("Recovered."));
        await SeedAsync(harness.Inbox, Payload("1234", "15551234567", "wamid.tool2", "Hello", 1720000000));

        var processed = await harness.Worker.ProcessInboxAsync(10, CancellationToken.None);

        Assert.Equal(1, processed);
        var entry = Assert.Single(harness.Outbox.All);
        Assert.Equal("Recovered.", entry.Message.Text);
    }

    [Fact]
    public async Task ProcessInboxAsync_ApprovalRequested_EnqueuesApprovalMessage()
    {
        var harness = Create(run: (_, __) => FakeAgentRuntime.ApprovalRequired());
        await SeedAsync(harness.Inbox, Payload("1234", "15551234567", "wamid.approve", "Hello", 1720000000));

        var processed = await harness.Worker.ProcessInboxAsync(10, CancellationToken.None);

        Assert.Equal(1, processed);
        var entry = Assert.Single(harness.Outbox.All);
        Assert.Equal(harness.Options.ApprovalRequiredMessage, entry.Message.Text);
    }

    [Fact]
    public async Task ProcessInboxAsync_RefusedCallFollowedByAnApprovalRequest_AsksForApproval()
    {
        var harness = Create(run: (_, __) => Refused(AgentRunEventType.ApprovalRequested));
        await SeedAsync(harness.Inbox, Payload("1234", "15551234567", "wamid.denied-approve", "Hello", 1720000000));

        await harness.Worker.ProcessInboxAsync(10, CancellationToken.None);

        Assert.Equal(harness.Options.ApprovalRequiredMessage, Assert.Single(harness.Outbox.All).Message.Text);
    }

    [Theory]
    [InlineData("Done another way.")]
    [InlineData(null)]
    public async Task ProcessInboxAsync_RefusedCall_FailsOnlyWhenNothingWasAnswered(string? answer)
    {
        var harness = Create(run: (_, __) => Refused(AgentRunEventType.RunCompleted, answer));
        await SeedAsync(harness.Inbox, Payload("1234", "15551234567", "wamid.denied", "Hello", 1720000000));

        await harness.Worker.ProcessInboxAsync(10, CancellationToken.None);

        Assert.Equal(answer ?? harness.Options.AgentFailureMessage, Assert.Single(harness.Outbox.All).Message.Text);
    }

    private static async IAsyncEnumerable<AgentRunEvent> Refused(AgentRunEventType then, string? answer = null)
    {
        await Task.Yield();
        yield return new AgentRunEvent(AgentRunEventType.ToolAuthorizationDenied, "Refused.", Now);
        if (answer is not null)
        {
            yield return new AgentRunEvent(AgentRunEventType.OutputDeltaProduced, answer, Now);
        }

        yield return new AgentRunEvent(then, "next", Now);
    }

    private static async IAsyncEnumerable<AgentRunEvent> SlowRun(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
    {
        yield return new AgentRunEvent(AgentRunEventType.OutputDeltaProduced, "partial", Now);
        await Task.Delay(Timeout.InfiniteTimeSpan, token);
    }

    private static Harness Create(
        Func<AgentRunRequest, CancellationToken, IAsyncEnumerable<AgentRunEvent>>? run = null,
        HttpMessageHandler? mediaHandler = null,
        IChannelInboundNormalizer? normalizer = null,
        IChannelActivityObserver? activityObserver = null,
        Lari.AI.Core.Identity.Ports.ITenantStore? tenants = null)
        => Create(RouterAgentId, run, mediaHandler, normalizer, activityObserver, tenants);

    private static Harness Create(
        Guid? routerAgentId,
        Func<AgentRunRequest, CancellationToken, IAsyncEnumerable<AgentRunEvent>>? run = null,
        HttpMessageHandler? mediaHandler = null,
        IChannelInboundNormalizer? normalizer = null,
        IChannelActivityObserver? activityObserver = null,
        Lari.AI.Core.Identity.Ports.ITenantStore? tenants = null)
    {
        var options = TestFixtures.Options(routerAgentId);
        var clock = new MutableTimeProvider(Now);
        var inbox = new InMemoryWhatsAppWebhookInbox(clock);
        var outbox = new InMemoryChannelOutboxStore();
        var handoff = new InMemoryHumanHandoffService();
        var mediaStorage = new InMemoryObjectStorage();
        var agent = new FakeAgentRuntime(run ?? ((_, __) => FakeAgentRuntime.Output("Hi, ", "how ", "can I help?")));
        var mediaDownloader = new WhatsAppMediaDownloader(
            new WhatsAppCloudApiClient(
                new HttpClient(mediaHandler ?? new ThrowOnUseHandler())
                {
                    BaseAddress = new Uri("https://graph.facebook.com/"),
                },
                TestFixtures.OptionsWrapper(options)),
            new FakeStorageUsageResolver(mediaStorage),
            TestFixtures.OptionsWrapper(options));
        var worker = new WhatsAppInboxWorker(
            inbox,
            normalizer ?? new WhatsAppInboundNormalizer(),
            new InMemoryWhatsAppProcessedEventStore(),
            new InMemoryChannelConversationResolver(TestFixtures.OptionsWrapper(options)),
            handoff,
            outbox,
            new WhatsAppStatusProcessor(outbox),
            agent,
            mediaDownloader,
            TestFixtures.OptionsWrapper(options),
            clock,
            activityObserver is null ? null : new[] { activityObserver },
            tenants);

        return new Harness(worker, inbox, outbox, handoff, agent, clock, options, mediaStorage);
    }

    private static async Task SeedAsync(
        InMemoryWhatsAppWebhookInbox inbox,
        string payload)
        => await inbox.StoreAsync(
            Encoding.UTF8.GetBytes(payload),
            "sha256=test",
            Now,
            CancellationToken.None);

    private static string Payload(
        string phoneNumberId,
        string from,
        string messageId,
        string text,
        long timestamp)
        => $$"""
        {
          "object": "whatsapp_business_account",
          "entry": [
            {
              "id": "WABA",
              "changes": [
                {
                  "field": "messages",
                  "value": {
                    "metadata": { "phone_number_id": "{{phoneNumberId}}" },
                    "messages": [
                      {
                        "from": "{{from}}",
                        "id": "{{messageId}}",
                        "timestamp": "{{timestamp}}",
                        "type": "text",
                        "text": { "body": "{{text}}" }
                      }
                    ]
                  }
                }
              ]
            }
          ]
        }
        """;

    private static string StatusPayload(string messageId, string status, string entryId = "WABA")
        => $$"""
        {
          "object": "whatsapp_business_account",
          "entry": [
            {
              "id": "{{entryId}}",
              "changes": [
                {
                  "field": "messages",
                  "value": {
                    "metadata": { "phone_number_id": "1234" },
                    "statuses": [
                      {
                        "id": "{{messageId}}",
                        "status": "{{status}}",
                        "timestamp": "1720000001"
                      }
                    ]
                  }
                }
              ]
            }
          ]
        }
        """;

    private static string InteractivePayload(
        string phoneNumberId,
        string from,
        string messageId,
        long timestamp)
        => $$"""
        {
          "object": "whatsapp_business_account",
          "entry": [
            {
              "id": "WABA",
              "changes": [
                {
                  "field": "messages",
                  "value": {
                    "metadata": { "phone_number_id": "{{phoneNumberId}}" },
                    "messages": [
                      {
                        "from": "{{from}}",
                        "id": "{{messageId}}",
                        "timestamp": "{{timestamp}}",
                        "type": "interactive",
                        "interactive": {
                          "type": "button_reply",
                          "button_reply": { "id": "b1", "title": "Sim" }
                        }
                      }
                    ]
                  }
                }
              ]
            }
          ]
        }
        """;

    private static string ImagePayload(
        string phoneNumberId,
        string from,
        string messageId,
        long timestamp)
        => $$"""
        {
          "object": "whatsapp_business_account",
          "entry": [
            {
              "id": "WABA",
              "changes": [
                {
                  "field": "messages",
                  "value": {
                    "metadata": { "phone_number_id": "{{phoneNumberId}}" },
                    "messages": [
                      {
                        "from": "{{from}}",
                        "id": "{{messageId}}",
                        "timestamp": "{{timestamp}}",
                        "type": "image",
                        "image": {
                          "id": "media-9",
                          "mime_type": "image/jpeg",
                          "sha256": "abc"
                        }
                      }
                    ]
                  }
                }
              ]
            }
          ]
        }
        """;

    private sealed record Harness(
        WhatsAppInboxWorker Worker,
        InMemoryWhatsAppWebhookInbox Inbox,
        InMemoryChannelOutboxStore Outbox,
        InMemoryHumanHandoffService Handoff,
        FakeAgentRuntime Agent,
        MutableTimeProvider Clock,
        WhatsAppOptions Options,
        InMemoryObjectStorage MediaStorage);

    private sealed class ThrowOnUseHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
            => throw new InvalidOperationException("Unexpected HTTP call in media-disabled test.");
    }

    private sealed class ThrowingNormalizer : IChannelInboundNormalizer
    {
        public int CallCount { get; private set; }

        public ValueTask<IReadOnlyCollection<InboundChannelEvent>> NormalizeAsync(
            ReadOnlyMemory<byte> payload,
            CancellationToken cancellationToken)
        {
            CallCount++;
            throw new InvalidOperationException("Malformed webhook payload.");
        }
    }

    private sealed class RecordingActivityObserver : IChannelActivityObserver
    {
        public List<ChannelActivityObservation> Observations { get; } = [];

        public Task ObserveAsync(
            ChannelActivityObservation observation,
            CancellationToken cancellationToken)
        {
            Observations.Add(observation);
            return Task.CompletedTask;
        }
    }

    private sealed class StubHttpMessageHandler(
        Func<HttpRequestMessage, Task<HttpResponseMessage>> handler)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
            => handler(request);
    }
}
