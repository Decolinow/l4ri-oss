using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Generation.Domain;
using Lari.AI.Core.Generation.Ports;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Voice.Domain;
using Lari.AI.Core.Voice.Ports;
using Lari.AI.Runtime.Voice;
using Xunit;

namespace Lari.AI.Runtime.Tests.Voice;

public sealed class VoiceInputServiceTests
{
    private readonly InMemoryVoiceSettingsStore _settings = new();
    private readonly InMemoryVoiceActivityStore _activity = new();
    private readonly FakeEngine _engine = new();
    private readonly FakeArchive _archive = new();
    private readonly FakeAudit _audit = new();
    private double _duration = 12.4;

    [Fact]
    public async Task ARecordingBecomesATranscriptKeptForSevenDaysAndAuditedWithoutItsWords()
    {
        var transcript = await Service().TranscribeAsync(Request(), TestContext.Current.CancellationToken);

        Assert.Equal("oi mundo", transcript.Text);
        Assert.Equal(InputOrigin.VoiceTranscript, transcript.Origin);
        Assert.True(transcript.ProcessedLocally);
        Assert.Equal("media-1", transcript.AudioMediaId);
        Assert.Equal(("audio/webm", 7), (_archive.ContentType, _archive.RetentionDays));
        Assert.Equal("pt", _engine.Request!.Language);
        Assert.Equal("audio/wav", _engine.Request.ContentType);
        Assert.Equal(("t", "u"), (_engine.Scope!.TenantId, _engine.Scope.UserId));
        var entry = Assert.Single(_audit.Entries);
        Assert.Equal(SecurityAuditAction.VoiceTranscribed, entry.Action);
        Assert.DoesNotContain("oi mundo", entry.Detail);
    }

    [Theory]
    [InlineData(VoiceInputKind.Message, 121, 120)]
    [InlineData(VoiceInputKind.ConversationUtterance, 61, 60)]
    [InlineData(VoiceInputKind.ChannelNote, 301, 300)]
    public async Task AudioLongerThanItsKindAllowsIsRefusedWholeAndNeverReachesTheEngine(VoiceInputKind kind, double duration, int limit)
    {
        _duration = duration;

        var refused = await Refused(Request() with { Kind = kind });

        Assert.Equal(VoiceRefusalReason.AudioTooLong, refused.Reason);
        Assert.Equal((limit, (long)duration), (refused.Limit, refused.Actual));
        Assert.Null(_engine.Request);
        Assert.Null(_archive.ContentType);
    }

    [Fact]
    public async Task TheConfiguredSizeAndDailyMinutesAreEnforced()
    {
        var token = TestContext.Current.CancellationToken;
        await _settings.SaveLimitsAsync("t", new VoiceLimitsOptions { MaxMessageBytes = 1024 * 1024, DailyMinutesPerUser = 0 }, token);

        Assert.Equal(VoiceRefusalReason.AudioTooLarge, (await Refused(Request() with { Audio = new byte[(1024 * 1024) + 1] })).Reason);
        Assert.Equal(VoiceRefusalReason.DailyMinutesExhausted, (await Refused(Request())).Reason);
        Assert.Null(_engine.Request);
    }

    [Fact]
    public async Task AFailingEngineIsReportedGivesTheMinutesBackAndIsNotReplaced()
    {
        _engine.Failure = new InvalidOperationException("down");

        var refused = await Refused(Request());

        Assert.Equal(VoiceRefusalReason.EngineUnavailable, refused.Reason);
        Assert.Equal(0, await _activity.GetSecondsAsync("t", "u", Lari.AI.Core.Billing.Domain.SpendCalendar.DayOf(DateTimeOffset.UtcNow), TestContext.Current.CancellationToken));
        Assert.Equal([VoiceEngineOptions.LocalModuleName], _engine.Modules);
    }

    [Theory]
    [InlineData(VoiceInputKind.Message, 0)]
    [InlineData(VoiceInputKind.ConversationUtterance, 7)]
    public async Task NoAudioIsKeptWhenRetentionIsZeroOrInConversationByDefault(VoiceInputKind kind, int days)
    {
        await _settings.SaveLimitsAsync("t", new VoiceLimitsOptions { AudioRetentionDays = days }, TestContext.Current.CancellationToken);

        var transcript = await Service().TranscribeAsync(Request() with { Kind = kind }, TestContext.Current.CancellationToken);

        Assert.Null(transcript.AudioMediaId);
        Assert.Null(_archive.ContentType);
    }

    [Fact]
    public async Task ATranscriptIsReturnedWhenTheAudioCannotBeStored()
    {
        _archive.Failure = new InvalidOperationException("full");

        var transcript = await Service().TranscribeAsync(Request(), TestContext.Current.CancellationToken);

        Assert.Equal("oi mundo", transcript.Text);
        Assert.Null(transcript.AudioMediaId);
    }

    private VoiceInputService Service()
        => new(_settings, _activity, new FakeConverter(() => _duration), _engine, _archive, _audit);

    private Task<VoiceRefusedException> Refused(VoiceInputRequest request)
        => Assert.ThrowsAsync<VoiceRefusedException>(() => Service().TranscribeAsync(request, TestContext.Current.CancellationToken));

    private static VoiceInputRequest Request() => new("t", "u", [1, 2, 3], "audio/webm;codecs=opus", VoiceInputKind.Message);

    private sealed class FakeConverter(Func<double> duration) : IVoiceAudioConverter
    {
        public Task<PreparedVoiceAudio> ConvertAsync(byte[] audio, string contentType, int maxSeconds, CancellationToken cancellationToken = default)
            => Task.FromResult(new PreparedVoiceAudio([9], duration()));
    }

    private sealed class FakeEngine : ITranscriptionClientProvider, ITranscriptionClient
    {
        public List<string?> Modules { get; } = [];

        public TranscriptionRequest? Request { get; private set; }

        public GenerationUsageContext? Scope { get; private set; }

        public Exception? Failure { get; set; }

        public ValueTask<ITranscriptionClient?> GetClientAsync(string? name, string? tenantId, CancellationToken cancellationToken = default)
        {
            Modules.Add(name);
            return ValueTask.FromResult<ITranscriptionClient?>(this);
        }

        public IReadOnlyList<string> GetRegisteredClientNames() => [VoiceEngineOptions.LocalModuleName];

        public Task<TranscriptionResult> TranscribeAsync(TranscriptionRequest request, CancellationToken cancellationToken = default)
        {
            Request = request;
            Scope = GenerationUsageScope.Current;
            return Failure is null
                ? Task.FromResult(new TranscriptionResult(" oi mundo ", [], "fake"))
                : Task.FromException<TranscriptionResult>(Failure);
        }
    }

    private sealed class FakeArchive : IVoiceAudioArchive
    {
        public string? ContentType { get; private set; }

        public int RetentionDays { get; private set; }

        public Exception? Failure { get; set; }

        public Task<string> SaveAsync(
            string tenantId, string userId, byte[] audio, string contentType, string source, string? sessionId, int retentionDays,
            CancellationToken cancellationToken = default)
        {
            if (Failure is not null)
            {
                return Task.FromException<string>(Failure);
            }

            (ContentType, RetentionDays) = (contentType, retentionDays);
            return Task.FromResult("media-1");
        }
    }

    private sealed class FakeAudit : ISecurityAuditStore
    {
        public List<SecurityAuditEntry> Entries { get; } = [];

        public ValueTask RecordAsync(SecurityAuditEntry entry, CancellationToken cancellationToken = default)
        {
            Entries.Add(entry);
            return ValueTask.CompletedTask;
        }

        public ValueTask<IReadOnlyList<SecurityAuditEntry>> ListAsync(string tenantId, string? userId, int limit, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IReadOnlyList<SecurityAuditEntry>>(Entries);
    }
}
