using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Voice.Domain;
using Lari.AI.Core.Voice.Ports;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Lari.AI.Runtime.Voice;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Voice;

public class ConversationSessionTests
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;

    private sealed class Sink : IConversationSink
    {
        private readonly Channel<(string Method, object Payload)> _sent = Channel.CreateUnbounded<(string, object)>();

        public List<(string Method, object Payload)> Seen { get; } = [];

        public Task SendAsync(string method, object payload, CancellationToken cancellationToken)
        {
            _sent.Writer.TryWrite((method, payload));
            return Task.CompletedTask;
        }

        public async Task<T> WaitAsync<T>()
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            while (true)
            {
                var item = await _sent.Reader.ReadAsync(timeout.Token);
                Seen.Add(item);
                if (item.Payload is T payload)
                    return payload;
            }
        }
    }

    private sealed class Replies : IVoiceReplyService
    {
        public bool Hold { get; init; }

        public async IAsyncEnumerable<VoiceReplySegment> SynthesizeAsync(
            VoiceReplyRequest request, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var index = 0;
            foreach (var sentence in SentenceSplitter.Split(request.Text))
            {
                yield return new VoiceReplySegment(index++, sentence, new byte[] { 1 }, "audio/wav", "local-speech", true);
                if (Hold)
                    await Task.Delay(Timeout.Infinite, cancellationToken);
            }
        }
    }

    private sealed class Streaming : IStreamingTranscriptionClientProvider, IStreamingTranscriptionClient, IStreamingTranscriptionSession
    {
        private readonly Channel<TranscriptionUpdate> _updates = Channel.CreateUnbounded<TranscriptionUpdate>();

        public ValueTask<IStreamingTranscriptionClient?> GetClientAsync(string module, string tenantId, CancellationToken cancellationToken = default)
            => new((IStreamingTranscriptionClient?)this);

        public Task<IStreamingTranscriptionSession> OpenAsync(StreamingTranscriptionRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult<IStreamingTranscriptionSession>(this);

        public ValueTask SendAsync(ReadOnlyMemory<byte> pcm, CancellationToken cancellationToken = default)
        {
            _updates.Writer.TryWrite(new TranscriptionUpdate("bom", IsFinal: false));
            return default;
        }

        public ValueTask EndUtteranceAsync(CancellationToken cancellationToken = default)
        {
            _updates.Writer.TryWrite(new TranscriptionUpdate("bom dia", IsFinal: true));
            return default;
        }

        public ValueTask CompleteAsync(CancellationToken cancellationToken = default) => default;

        public IAsyncEnumerable<TranscriptionUpdate> ReadUpdatesAsync(CancellationToken cancellationToken = default)
            => _updates.Reader.ReadAllAsync(cancellationToken);

        public ValueTask DisposeAsync() => default;
    }

    private sealed class Fixture
    {
        public Sink Sink { get; } = new();
        public InMemoryRunStore Runs { get; } = new();
        public InMemoryAgentRunEventStore Events { get; } = new();
        public InMemoryRunEventBus Bus { get; } = new();
        public InMemoryVoiceActivityStore Activity { get; } = new();
        public InMemoryVoiceSettingsStore Settings { get; } = new();
        public Mock<IVoiceInputService> Input { get; } = new();
        public AgentRun Run { get; } = new(
            AgentRunId.Create(), new AgentId(Guid.NewGuid()), new AgentVersionId(Guid.NewGuid()), AgentRunState.Running, "bom dia", "t",
            DateTimeOffset.UtcNow);

        public async Task<ConversationSession> StartAsync(IStreamingTranscriptionClientProvider? streaming = null, bool hold = false)
        {
            await Runs.CreateAsync(Run, Ct);
            var session = new ConversationSession(
                "t", "u", new VoiceConversationOptions(),
                new ConversationDependencies(Settings, Activity, Input.Object, new Replies { Hold = hold }, Runs, Events, Bus)
                {
                    Streaming = streaming
                },
                Sink);
            await session.StartAsync(Ct);
            return session;
        }

        public ValueTask AddAsync(long sequence, AgentRunEventType type, string? data = null)
            => Events.AppendAsync(
                new AgentRunEvent(type, type.ToString(), DateTimeOffset.UtcNow)
                {
                    RunId = Run.Id,
                    TenantId = "t",
                    Sequence = sequence,
                    Data = data
                },
                Ct);
    }

    [Fact]
    public async Task SpeechBecomesPartialAndFinalAndTheReplyIsSpokenSentenceBySentence()
    {
        var fixture = new Fixture();
        await using var session = await fixture.StartAsync(new Streaming());

        await session.AppendAudioAsync(new byte[3200]);
        Assert.Equal("bom", (await fixture.Sink.WaitAsync<VoicePartialEvent>()).Text);
        var turnId = await session.EndUtteranceAsync();
        var final = await fixture.Sink.WaitAsync<VoiceFinalEvent>();
        Assert.Equal((turnId, "bom dia", InputOrigin.VoiceTranscript), (final.TurnId, final.Text, final.Origin));

        await fixture.AddAsync(1, AgentRunEventType.OutputDeltaProduced, "Olá. Tudo");
        await fixture.AddAsync(2, AgentRunEventType.OutputDeltaProduced, " bem?");
        await fixture.AddAsync(3, AgentRunEventType.RunCompleted);
        session.SpeakRun(fixture.Run, turnId);
        var finished = await fixture.Sink.WaitAsync<VoiceReplyFinishedEvent>();

        Assert.False(finished.Interrupted);
        Assert.Equal(["Olá.", "Tudo bem?"], fixture.Sink.Seen.Select(item => item.Payload).OfType<VoiceSegmentEvent>().Select(s => s.Text));
        var stages = fixture.Sink.Seen.Select(item => item.Payload).OfType<VoiceTimingEvent>().Select(t => t.Stage).ToList();
        Assert.Contains("voice.stt_final", stages);
        Assert.Contains("voice.tts_first_audio", stages);
    }

    [Fact]
    public async Task InterruptingStopsTheSpeech()
    {
        var fixture = new Fixture();
        await using var session = await fixture.StartAsync(hold: true);
        await fixture.AddAsync(1, AgentRunEventType.OutputDeltaProduced, "Um. Dois.");
        await fixture.AddAsync(2, AgentRunEventType.RunCompleted);

        session.SpeakRun(fixture.Run, null);
        await fixture.Sink.WaitAsync<VoiceSegmentEvent>();
        session.Interrupt();

        Assert.True((await fixture.Sink.WaitAsync<VoiceReplyFinishedEvent>()).Interrupted);
        Assert.Single(fixture.Sink.Seen, item => item.Payload is VoiceSegmentEvent);
    }

    [Fact]
    public async Task WithoutStreamingTheWholeUtteranceIsTranscribedAsWav()
    {
        var fixture = new Fixture();
        VoiceInputRequest? asked = null;
        fixture.Input.Setup(i => i.TranscribeAsync(It.IsAny<VoiceInputRequest>(), It.IsAny<CancellationToken>()))
            .Callback((VoiceInputRequest request, CancellationToken _) => asked = request)
            .ReturnsAsync(new VoiceTranscript("oi", InputOrigin.VoiceTranscript, 0.1, "local-speech", true));
        await using var session = await fixture.StartAsync();

        await session.AppendAudioAsync(new byte[3200]);
        await session.EndUtteranceAsync();

        Assert.Equal("oi", (await fixture.Sink.WaitAsync<VoiceFinalEvent>()).Text);
        Assert.Equal((VoiceInputKind.ConversationUtterance, 3244), (asked!.Kind, asked.Audio.Length));
    }

    [Fact]
    public async Task AnUtteranceOverTheLimitIsRefusedWhole()
    {
        var fixture = new Fixture();
        await fixture.Settings.SaveLimitsAsync("t", new VoiceLimitsOptions { MaxUtteranceSeconds = 10 }, Ct);
        await using var session = await fixture.StartAsync();

        for (var sent = 0; sent <= 10 * 32000; sent += ConversationSession.MaxChunkBytes)
            await session.AppendAudioAsync(new byte[ConversationSession.MaxChunkBytes]);

        Assert.Equal("voice_audio_too_long", (await fixture.Sink.WaitAsync<VoiceErrorEvent>()).Code);
        Assert.Null(await session.EndUtteranceAsync());
        fixture.Input.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task AnApprovalIsAnnouncedAndNeverDecided()
    {
        var fixture = new Fixture();
        await using var session = await fixture.StartAsync();
        await fixture.AddAsync(1, AgentRunEventType.ApprovalRequested);
        await fixture.AddAsync(2, AgentRunEventType.RunCancelled);

        session.SpeakRun(fixture.Run, null);
        await fixture.Sink.WaitAsync<VoiceApprovalRequiredEvent>();

        Assert.Equal("Preciso da sua aprovação na tela.", (await fixture.Sink.WaitAsync<VoiceSegmentEvent>()).Text);
    }

    [Theory]
    [InlineData("O Sr. Silva chegou", null)]
    [InlineData("1. Primeiro", null)]
    [InlineData("Pronto. Agora", "Pronto.")]
    [InlineData("```\na. B\n", null)]
    [InlineData("| a |\n| b |\n", null)]
    [InlineData("| a |\n| b |\nfim", "| a |\n| b |\n")]
    public void OnlyCompleteTextIsReadyToSpeak(string delta, string? ready)
        => Assert.Equal(ready, new SpeakableTextBuffer().Append(delta));
}
