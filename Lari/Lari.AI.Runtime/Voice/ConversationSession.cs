using System.Buffers.Binary;
using System.Globalization;
using System.Text.Json;
using System.Threading.Channels;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Voice.Domain;
using Lari.AI.Core.Voice.Ports;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Voice;

/// <summary>Where a conversation session sends its events.</summary>
public interface IConversationSink
{
    /// <summary>Calls the client method with the payload.</summary>
    Task SendAsync(string method, object payload, CancellationToken cancellationToken);
}

/// <summary>What a conversation session works with.</summary>
public sealed record ConversationDependencies(
    IVoiceSettingsStore Settings,
    IVoiceActivityStore Activity,
    IVoiceInputService Input,
    IVoiceReplyService Replies,
    IRunStore Runs,
    IAgentRunEventStore Events,
    IRunEventBus EventBus)
{
    /// <summary>Streaming transcription; without it whole utterances are transcribed.</summary>
    public IStreamingTranscriptionClientProvider? Streaming { get; init; }

    /// <summary>Keeps conversation audio when the tenant asks for it.</summary>
    public IVoiceAudioArchive? Archive { get; init; }

    /// <summary>The audit trail.</summary>
    public ISecurityAuditStore? Audit { get; init; }

    /// <summary>The clock.</summary>
    public TimeProvider Clock { get; init; } = TimeProvider.System;

    /// <summary>The logger.</summary>
    public ILogger? Logger { get; init; }
}

/// <summary>
/// One spoken conversation of one user. It turns the audio of each utterance into a transcript, and reads the reply of a run the
/// caller started aloud, sentence by sentence, while the run streams. It never starts a run and never approves anything.
/// </summary>
/// <remarks>
/// <see cref="AppendAudioAsync"/> and <see cref="EndUtteranceAsync"/> have one caller at a time; transcripts and speech are
/// produced in the background and sent to the sink. Streaming transcription is used only for the local engine, which costs
/// nothing; every other case goes through <see cref="IVoiceInputService"/>, which records cost.
/// </remarks>
public sealed class ConversationSession : IAsyncDisposable
{
    /// <summary>The largest piece of audio accepted in one call, about half a second.</summary>
    public const int MaxChunkBytes = 16 * 1024;

    private const int BytesPerSecond =
        VoiceAudio.StreamingSampleRate * VoiceAudio.StreamingChannels * VoiceAudio.StreamingBitsPerSample / 8;

    private readonly string _tenantId;
    private readonly string _userId;
    private readonly VoiceConversationOptions _options;
    private readonly ConversationDependencies _deps;
    private readonly IConversationSink _sink;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly CancellationToken _token;
    private readonly object _gate = new();
    private readonly Queue<Utterance> _pending = new();

    private VoiceLimitsOptions _limits = new();
    private VoiceEngineOptions _engines = new();
    private string? _language;
    private string? _languageCode;
    private IStreamingTranscriptionClient? _streaming;
    private IStreamingTranscriptionSession? _stream;
    private Utterance? _current;
    private Utterance? _last;
    private Task _batch = Task.CompletedTask;
    private Task _reply = Task.CompletedTask;
    private CancellationTokenSource? _replyStop;
    private DateTimeOffset _startedAt;
    private DateTimeOffset _activeAt;
    private int _transcribing;
    private int _ended;

    /// <summary>Creates a session; <see cref="StartAsync"/> opens it.</summary>
    public ConversationSession(
        string tenantId, string userId, VoiceConversationOptions options, ConversationDependencies dependencies, IConversationSink sink)
    {
        _tenantId = tenantId;
        _userId = userId;
        _options = options;
        _deps = dependencies;
        _sink = sink;
        _token = _lifetime.Token;
    }

    /// <summary>True once the session ended.</summary>
    public bool Ended => Volatile.Read(ref _ended) == 1;

    /// <summary>The reply being read, completed when there is none.</summary>
    public Task ReplyTask => _reply;

    /// <summary>Called once when the session ends.</summary>
    public Func<ValueTask>? OnEnded { get; set; }

    /// <summary>Reads the tenant's settings and opens the session.</summary>
    /// <exception cref="VoiceRefusedException">The user has no voice minutes left or the engine is unavailable.</exception>
    public async Task<VoiceConversationInfo> StartAsync(CancellationToken cancellationToken = default)
    {
        _limits = await _deps.Settings.GetLimitsAsync(_tenantId, cancellationToken).ConfigureAwait(false) ?? new VoiceLimitsOptions();
        _engines = await _deps.Settings.GetEnginesAsync(_tenantId, cancellationToken).ConfigureAwait(false) ?? new VoiceEngineOptions();
        var preferences = await _deps.Settings.GetPreferencesAsync(_tenantId, _userId, cancellationToken).ConfigureAwait(false)
            ?? new VoicePreferences();
        _language = _options.Language ?? preferences.Language;
        _languageCode = (preferences with { Language = _language }).LanguageCode;

        if (await MinutesExhaustedAsync(cancellationToken).ConfigureAwait(false))
            throw new VoiceRefusedException(VoiceRefusalReason.DailyMinutesExhausted, MinutesMessage()) { Limit = _limits.DailyMinutesPerUser };

        _streaming = await ResolveStreamingAsync(cancellationToken).ConfigureAwait(false);
        _startedAt = _activeAt = _deps.Clock.GetUtcNow();
        return new VoiceConversationInfo(
            VoiceAudio.StreamingSampleRate,
            MaxChunkBytes,
            _limits.EndOfSpeechSilenceMilliseconds,
            _limits.MaxUtteranceSeconds,
            _limits.ConversationSessionMinutes,
            _limits.ConversationIdleSeconds,
            _streaming is not null && _options.PartialResults);
    }

    /// <summary>Takes the next piece of the utterance being said.</summary>
    public async Task AppendAudioAsync(ReadOnlyMemory<byte> pcm)
    {
        if (Ended || pcm.Length == 0)
            return;
        if (pcm.Length > MaxChunkBytes)
        {
            await ErrorAsync("voice_chunk_too_large", "The audio piece is too large.", null, MaxChunkBytes, pcm.Length).ConfigureAwait(false);
            return;
        }

        _activeAt = _deps.Clock.GetUtcNow();
        var utterance = _current;
        if (utterance is null)
        {
            utterance = new Utterance(Guid.CreateVersion7().ToString("N"));
            lock (_gate)
                _current = utterance;
            if (await MinutesExhaustedAsync(_token).ConfigureAwait(false))
            {
                utterance.Dropped = true;
                await ErrorAsync("voice_daily_minutes_exhausted", MinutesMessage(), utterance.TurnId, _limits.DailyMinutesPerUser).ConfigureAwait(false);
                return;
            }

            await OpenStreamAsync(utterance).ConfigureAwait(false);
        }

        if (utterance.Dropped)
            return;

        if (utterance.Pcm.Length + pcm.Length > (long)_limits.MaxUtteranceSeconds * BytesPerSecond)
        {
            // Refused whole, never cut; the engine's session holds part of it, so it is given up too.
            utterance.Dropped = true;
            await FailStreamAsync(_stream).ConfigureAwait(false);
            await ErrorAsync(
                "voice_audio_too_long",
                string.Create(CultureInfo.InvariantCulture, $"What was said is longer than {_limits.MaxUtteranceSeconds} seconds. Say it in shorter parts."),
                utterance.TurnId, _limits.MaxUtteranceSeconds).ConfigureAwait(false);
            return;
        }

        utterance.Pcm.Write(pcm.Span);
        if (_stream is { } stream && !utterance.BatchOnly)
        {
            try
            {
                await stream.SendAsync(pcm, _token).ConfigureAwait(false);
            }
            catch (Exception exception) when (!_token.IsCancellationRequested)
            {
                _deps.Logger?.LogWarning(exception, "Streaming transcription failed; the utterance is transcribed whole.");
                await FailStreamAsync(stream).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Ends the utterance; its transcript follows as an event. Returns the turn id, or <c>null</c> when there was none.</summary>
    public async Task<string?> EndUtteranceAsync()
    {
        Utterance? utterance;
        lock (_gate)
        {
            utterance = _current;
            _current = null;
        }

        if (Ended || utterance is null || utterance.Dropped || utterance.Pcm.Length == 0)
            return null;

        utterance.EndedAt = _deps.Clock.GetTimestamp();
        _last = utterance;
        await SendAsync(VoiceConversationEvents.State, new VoiceStateEvent("transcribing")).ConfigureAwait(false);

        var stream = _stream;
        if (stream is null || utterance.BatchOnly)
        {
            StartBatch(utterance);
            return utterance.TurnId;
        }

        utterance.Day = SpendCalendar.DayOf(_deps.Clock.GetUtcNow());
        var seconds = (long)Math.Ceiling(utterance.Seconds);
        if (!await _deps.Activity.TryAddSecondsAsync(
                _tenantId, _userId, utterance.Day, seconds, _limits.DailyMinutesPerUser * 60L, _token).ConfigureAwait(false))
        {
            await FailStreamAsync(stream).ConfigureAwait(false);
            await ErrorAsync("voice_daily_minutes_exhausted", MinutesMessage(), utterance.TurnId, _limits.DailyMinutesPerUser).ConfigureAwait(false);
            return utterance.TurnId;
        }

        utterance.ChargedSeconds = seconds;
        Interlocked.Increment(ref _transcribing);
        lock (_gate)
            _pending.Enqueue(utterance);
        try
        {
            await stream.EndUtteranceAsync(_token).ConfigureAwait(false);
        }
        catch (Exception exception) when (!_token.IsCancellationRequested)
        {
            _deps.Logger?.LogWarning(exception, "Streaming transcription failed; the utterance is transcribed whole.");
            await FailStreamAsync(stream).ConfigureAwait(false);
        }

        return utterance.TurnId;
    }

    /// <summary>
    /// Reads the reply of the run aloud as it streams, replacing a reply still being read. The caller has checked that the run is
    /// the user's.
    /// </summary>
    public void SpeakRun(AgentRun run, string? turnId)
    {
        ArgumentNullException.ThrowIfNull(run);
        if (Ended)
            return;

        lock (_gate)
        {
            _replyStop?.Cancel();
            var stop = CancellationTokenSource.CreateLinkedTokenSource(_token);
            _replyStop = stop;
            var token = stop.Token;
            var previous = _reply;
            var turn = _last is { } last && last.TurnId == turnId ? last : null;
            _reply = Task.Run(async () =>
            {
                await previous.ConfigureAwait(false);
                await ReadReplyAsync(run, turnId, turn, token).ConfigureAwait(false);
            });
        }
    }

    /// <summary>Stops the speech. The run and its text go on.</summary>
    public void Interrupt()
    {
        lock (_gate)
            _replyStop?.Cancel();
    }

    /// <summary>Records a stage the client measured; other stages and impossible values are ignored.</summary>
    public async Task ReportTimingAsync(string? turnId, string stage, double milliseconds)
    {
        if (stage is not ("voice.vad_end" or "voice.playback_start" or "voice.barge_in") || !(milliseconds is >= 0 and <= 600_000))
            return;

        VoiceMetrics.Record(stage, _engines.SpeechModule, milliseconds);
        await SendAsync(VoiceConversationEvents.Timing, new VoiceTimingEvent(turnId, stage, milliseconds)).ConfigureAwait(false);
    }

    /// <summary>Ends the session when it passed its longest duration or heard nothing for too long.</summary>
    public async Task ExpireIfDueAsync()
    {
        if (Ended)
            return;

        var now = _deps.Clock.GetUtcNow();
        if (now - _startedAt >= TimeSpan.FromMinutes(_limits.ConversationSessionMinutes))
            await EndAsync("max_duration").ConfigureAwait(false);
        else if (_current is null && _reply.IsCompleted && Volatile.Read(ref _transcribing) == 0
            && now - _activeAt >= TimeSpan.FromSeconds(_limits.ConversationIdleSeconds))
            await EndAsync("idle").ConfigureAwait(false);
    }

    /// <summary>Ends the session and tells the client why; <c>null</c> says nothing, for a client that is gone.</summary>
    public async Task EndAsync(string? reason)
    {
        if (Interlocked.Exchange(ref _ended, 1) == 1)
            return;

        await _lifetime.CancelAsync().ConfigureAwait(false);
        IStreamingTranscriptionSession? stream;
        lock (_gate)
        {
            stream = _stream;
            _stream = null;
        }

        if (stream is not null)
            await stream.DisposeAsync().ConfigureAwait(false);

        // Before the session is released: the background work still uses its services.
        await _reply.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await _batch.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

        if (reason is not null)
        {
            try
            {
                await _sink.SendAsync(VoiceConversationEvents.SessionEnded, new VoiceSessionEndedEvent(reason), CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                _deps.Logger?.LogDebug(exception, "Could not tell the client the voice session ended.");
            }
        }

        if (OnEnded is { } ended)
            await ended().ConfigureAwait(false);
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync() => new(EndAsync(null));

    /// <summary>The wire code of a refusal.</summary>
    public static string CodeOf(VoiceRefusalReason reason) => reason switch
    {
        VoiceRefusalReason.AudioTooLong or VoiceRefusalReason.AudioTooLarge => "voice_audio_too_long",
        VoiceRefusalReason.DailyMinutesExhausted => "voice_daily_minutes_exhausted",
        VoiceRefusalReason.UnsupportedFormat or VoiceRefusalReason.UnreadableAudio => "voice_unreadable_audio",
        _ => "voice_engine_unavailable",
    };

    private async Task<IStreamingTranscriptionClient?> ResolveStreamingAsync(CancellationToken cancellationToken)
    {
        if (_deps.Streaming is null
            || !string.Equals(_engines.TranscriptionModule, VoiceEngineOptions.LocalModuleName, StringComparison.OrdinalIgnoreCase))
            return null;

        try
        {
            return await _deps.Streaming.GetClientAsync(_engines.TranscriptionModule, _tenantId, cancellationToken).ConfigureAwait(false);
        }
        catch (ModuleNotEnabledException exception)
        {
            throw new VoiceRefusedException(VoiceRefusalReason.EngineUnavailable, "Voice transcription is not available right now.", exception);
        }
    }

    private async Task OpenStreamAsync(Utterance utterance)
    {
        if (_streaming is null || _stream is not null)
            return;

        try
        {
            var stream = await _streaming.OpenAsync(
                new StreamingTranscriptionRequest { LanguageCode = _languageCode, PartialResults = _options.PartialResults },
                _token).ConfigureAwait(false);
            lock (_gate)
                _stream = stream;
            _ = Task.Run(() => ReadTranscriptsAsync(stream));
        }
        catch (Exception exception) when (!_token.IsCancellationRequested)
        {
            _deps.Logger?.LogWarning(exception, "Streaming transcription could not start; the utterance is transcribed whole.");
            utterance.BatchOnly = true;
        }
    }

    private async Task ReadTranscriptsAsync(IStreamingTranscriptionSession stream)
    {
        try
        {
            await foreach (var update in stream.ReadUpdatesAsync(_token).ConfigureAwait(false))
            {
                Utterance? utterance;
                lock (_gate)
                {
                    utterance = update.IsFinal
                        ? (_pending.TryDequeue(out var done) ? done : null)
                        : (_pending.TryPeek(out var waiting) ? waiting : _current);
                }

                if (utterance is null || utterance.Dropped)
                    continue;

                if (!update.IsFinal)
                {
                    await SendAsync(VoiceConversationEvents.Partial, new VoicePartialEvent(utterance.TurnId, update.Text)).ConfigureAwait(false);
                    continue;
                }

                try
                {
                    await KeepAndAuditAsync(utterance).ConfigureAwait(false);
                    await FinalAsync(
                        utterance,
                        new VoiceFinalEvent(
                            utterance.TurnId, update.Text.Trim(), InputOrigin.VoiceTranscript, utterance.Seconds, _engines.TranscriptionModule, true)
                        {
                            Language = update.Language,
                            Confidence = update.Confidence,
                        }).ConfigureAwait(false);
                }
                finally
                {
                    Interlocked.Decrement(ref _transcribing);
                }
            }
        }
        catch (Exception exception) when (!_token.IsCancellationRequested)
        {
            _deps.Logger?.LogWarning(exception, "Streaming transcription stopped.");
            await FailStreamAsync(stream).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The session ended.
        }
    }

    // Gives up the engine's session: what waited for it is transcribed whole, and the next utterance opens a new one.
    private async Task FailStreamAsync(IStreamingTranscriptionSession? stream)
    {
        if (stream is null)
            return;

        Utterance[] waiting;
        lock (_gate)
        {
            if (!ReferenceEquals(_stream, stream))
                return;
            _stream = null;
            waiting = [.. _pending];
            _pending.Clear();
            if (_current is { } current)
                current.BatchOnly = true;
        }

        await stream.DisposeAsync().ConfigureAwait(false);
        foreach (var utterance in waiting)
        {
            // The whole transcription charges the time itself.
            await _deps.Activity.RemoveSecondsAsync(_tenantId, _userId, utterance.Day, utterance.ChargedSeconds, CancellationToken.None)
                .ConfigureAwait(false);
            StartBatch(utterance);
            Interlocked.Decrement(ref _transcribing);
        }
    }

    // One at a time, so transcripts arrive in the order things were said.
    private void StartBatch(Utterance utterance)
    {
        Interlocked.Increment(ref _transcribing);
        lock (_gate)
        {
            var previous = _batch;
            _batch = Task.Run(async () =>
            {
                await previous.ConfigureAwait(false);
                await TranscribeWholeAsync(utterance).ConfigureAwait(false);
            });
        }
    }

    private async Task TranscribeWholeAsync(Utterance utterance)
    {
        try
        {
            var transcript = await _deps.Input.TranscribeAsync(
                new VoiceInputRequest(_tenantId, _userId, ToWav(utterance.Pcm.ToArray()), "audio/wav", VoiceInputKind.ConversationUtterance)
                {
                    Language = _options.Language,
                    SessionId = _options.SessionId,
                },
                _token).ConfigureAwait(false);
            await FinalAsync(
                utterance,
                new VoiceFinalEvent(
                    utterance.TurnId, transcript.Text, transcript.Origin, transcript.DurationSeconds, transcript.Engine, transcript.ProcessedLocally)
                {
                    Language = transcript.Language,
                    Confidence = transcript.Confidence,
                }).ConfigureAwait(false);
        }
        catch (VoiceRefusedException refused)
        {
            await RefusedAsync(refused, utterance.TurnId).ConfigureAwait(false);
        }
        catch (Exception exception) when (!_token.IsCancellationRequested)
        {
            _deps.Logger?.LogWarning(exception, "An utterance could not be transcribed.");
            await ErrorAsync("voice_error", "What was said could not be transcribed.", utterance.TurnId).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The session ended.
        }
        finally
        {
            Interlocked.Decrement(ref _transcribing);
        }
    }

    private async Task FinalAsync(Utterance utterance, VoiceFinalEvent final)
    {
        _activeAt = _deps.Clock.GetUtcNow();
        await SendAsync(VoiceConversationEvents.Final, final).ConfigureAwait(false);
        await TimingAsync(utterance, "voice.stt_final", _engines.TranscriptionModule).ConfigureAwait(false);
        await SendAsync(VoiceConversationEvents.State, new VoiceStateEvent(final.Text.Length == 0 ? "listening" : "thinking"))
            .ConfigureAwait(false);
    }

    private async Task KeepAndAuditAsync(Utterance utterance)
    {
        string? mediaId = null;
        if (_deps.Archive is not null && _limits.StoreConversationAudio && _limits.AudioRetentionDays > 0)
        {
            try
            {
                mediaId = await _deps.Archive.SaveAsync(
                    _tenantId, _userId, ToWav(utterance.Pcm.ToArray()), "audio/wav", "voice-conversation", _options.SessionId,
                    _limits.AudioRetentionDays, _token).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                _deps.Logger?.LogWarning(exception, "Conversation audio could not be kept.");
            }
        }

        if (_deps.Audit is null)
            return;

        try
        {
            // Neither the audio nor the transcript is written to the trail.
            await _deps.Audit.RecordAsync(
                new SecurityAuditEntry(
                    Guid.CreateVersion7(), _tenantId, _userId, mediaId ?? string.Empty, SecurityAuditAction.VoiceTranscribed,
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"Engine {_engines.TranscriptionModule}, {utterance.ChargedSeconds} seconds, {VoiceInputKind.ConversationUtterance}, audio {(mediaId is null ? "not kept" : "kept")}."),
                    _deps.Clock.GetUtcNow()),
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _deps.Logger?.LogWarning(exception, "Could not audit a transcription.");
        }
    }

    private async Task ReadReplyAsync(AgentRun run, string? turnId, Utterance? turn, CancellationToken stop)
    {
        var reply = new Reply(run.Id.Value, turnId, turn);
        var text = Channel.CreateUnbounded<string>();
        using var follow = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var producer = Task.CompletedTask;
        try
        {
            stop.ThrowIfCancellationRequested();
            await SendAsync(VoiceConversationEvents.State, new VoiceStateEvent("thinking")).ConfigureAwait(false);
            producer = FollowRunAsync(run, reply, text.Writer, follow.Token);
            await foreach (var chunk in text.Reader.ReadAllAsync(stop).ConfigureAwait(false))
                await SpeakAsync(chunk, reply, stop).ConfigureAwait(false);
            await producer.ConfigureAwait(false);
        }
        catch (VoiceRefusedException refused)
        {
            await RefusedAsync(refused, turnId).ConfigureAwait(false);
        }
        catch (Exception exception) when (!stop.IsCancellationRequested)
        {
            _deps.Logger?.LogWarning(exception, "The reply of run {RunId} could not be read aloud.", run.Id.Value);
            await ErrorAsync("voice_error", "The reply could not be read aloud.", turnId).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Interrupted.
        }
        finally
        {
            await follow.CancelAsync().ConfigureAwait(false);
            await producer.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            _activeAt = _deps.Clock.GetUtcNow();
        }

        await SendAsync(
            VoiceConversationEvents.ReplyFinished,
            new VoiceReplyFinishedEvent(turnId, reply.RunId, stop.IsCancellationRequested, reply.RestNotRead)).ConfigureAwait(false);
        await SendAsync(VoiceConversationEvents.State, new VoiceStateEvent("listening")).ConfigureAwait(false);
    }

    private async Task SpeakAsync(string chunk, Reply reply, CancellationToken stop)
    {
        if (reply.SpokenCharacters >= _limits.MaxSpokenCharacters)
        {
            reply.RestNotRead = true;
            return;
        }

        using var scope = GenerationUsageScope.Begin(new GenerationUsageContext(_tenantId, _userId, _options.SessionId));
        var request = new VoiceReplyRequest(_tenantId, _userId, chunk)
        {
            VoiceId = _options.VoiceId,
            Language = _language,
            Speed = _options.Speed,
            SessionId = _options.SessionId,
        };
        await foreach (var segment in _deps.Replies.SynthesizeAsync(request, stop).ConfigureAwait(false))
        {
            stop.ThrowIfCancellationRequested();
            reply.RestNotRead |= segment.RestNotRead;
            // The limit is per reply, and the reply reaches the service in several parts.
            if (reply.SpokenCharacters + segment.Text.Length > _limits.MaxSpokenCharacters)
            {
                reply.RestNotRead = true;
                reply.SpokenCharacters = _limits.MaxSpokenCharacters;
                return;
            }

            reply.SpokenCharacters += segment.Text.Length;
            var first = reply.Segments == 0;
            if (first)
                await SendAsync(VoiceConversationEvents.State, new VoiceStateEvent("speaking")).ConfigureAwait(false);
            await SendAsync(
                VoiceConversationEvents.Segment,
                new VoiceSegmentEvent(
                    reply.TurnId, reply.RunId, reply.Segments++, segment.Text, segment.Audio.ToArray(), segment.ContentType,
                    segment.Engine, segment.ProcessedLocally)).ConfigureAwait(false);
            if (first && reply.Turn is { } turn)
                await TimingAsync(turn, "voice.tts_first_audio", segment.Engine).ConfigureAwait(false);
        }
    }

    // Reads the stored history first and then the live stream, so nothing the run already said is missed.
    private async Task FollowRunAsync(AgentRun run, Reply reply, ChannelWriter<string> writer, CancellationToken token)
    {
        var buffer = new SpeakableTextBuffer();
        long last = 0;
        try
        {
            if (await ReplayAsync().ConfigureAwait(false))
                return;
            var state = (await _deps.Runs.GetAsync(run.Id, _tenantId, token).ConfigureAwait(false))?.State;
            if (state is AgentRunState.Completed or AgentRunState.Failed or AgentRunState.Cancelled or AgentRunState.TimedOut)
            {
                Flush();
                return;
            }

            while (true)
            {
                try
                {
                    await foreach (var runEvent in _deps.EventBus.SubscribeAsync(run.Id, last, token).ConfigureAwait(false))
                    {
                        var done = runEvent.Type == AgentRunEventType.HistoryReloadRequired
                            ? await ReplayAsync().ConfigureAwait(false)
                            : await HandleAsync(runEvent).ConfigureAwait(false);
                        if (done)
                            return;
                    }

                    Flush();
                    return;
                }
                catch (RunEventSubscriberFellBehindException)
                {
                    if (await ReplayAsync().ConfigureAwait(false))
                        return;
                }
            }
        }
        finally
        {
            writer.TryComplete();
        }

        async Task<bool> ReplayAsync()
        {
            var history = await _deps.Events.GetByRunAsync(_tenantId, run.Id, last, token).ConfigureAwait(false);
            var decided = history.Where(item => item.Type == AgentRunEventType.ApprovalDecided)
                .Select(item => item.Sequence).DefaultIfEmpty(0).Max();
            foreach (var item in history)
            {
                if (item.Type == AgentRunEventType.ApprovalRequested && item.Sequence < decided)
                    continue;
                if (await HandleAsync(item).ConfigureAwait(false))
                    return true;
            }

            return false;
        }

        // True when the run said its last word.
        async Task<bool> HandleAsync(AgentRunEvent runEvent)
        {
            if (runEvent.Sequence <= last)
                return false;
            last = runEvent.Sequence;

            // A delegated agent asks for approval on the root stream, and the user must hear about that too.
            if (runEvent.Type == AgentRunEventType.ApprovalRequested)
            {
                Flush();
                await SendAsync(VoiceConversationEvents.ApprovalRequired, new VoiceApprovalRequiredEvent(reply.TurnId, reply.RunId))
                    .ConfigureAwait(false);
                writer.TryWrite(string.Equals(_languageCode, "pt", StringComparison.Ordinal)
                    ? "Preciso da sua aprovação na tela."
                    : "I need your approval on the screen.");
                return false;
            }

            if (runEvent.SourceRunId is { } source && source != run.Id)
                return false;

            switch (runEvent.Type)
            {
                case AgentRunEventType.OutputDeltaProduced:
                    var delta = runEvent.Data switch
                    {
                        string value => value,
                        JsonElement { ValueKind: JsonValueKind.String } element => element.GetString()!,
                        _ => runEvent.Message,
                    };
                    if (!reply.HeardFirstToken && reply.Turn is { } turn)
                        await TimingAsync(turn, "run.first_token", _engines.SpeechModule).ConfigureAwait(false);
                    reply.HeardFirstToken = true;
                    if (buffer.Append(delta) is { } ready)
                        writer.TryWrite(ready);
                    return false;
                case AgentRunEventType.ToolCallRequested:
                    Flush();
                    return false;
                case AgentRunEventType.RunCompleted:
                case AgentRunEventType.RunCancelled:
                    Flush();
                    return true;
                case AgentRunEventType.RunFailed:
                case AgentRunEventType.BudgetExceeded:
                case AgentRunEventType.ContextLimitExceeded:
                    Flush();
                    await ErrorAsync("voice_run_failed", "The agent could not finish the answer.", reply.TurnId).ConfigureAwait(false);
                    return true;
                default:
                    return false;
            }
        }

        void Flush()
        {
            if (buffer.Flush() is { } rest)
                writer.TryWrite(rest);
        }
    }

    private async Task TimingAsync(Utterance turn, string stage, string engine)
    {
        var milliseconds = _deps.Clock.GetElapsedTime(turn.EndedAt).TotalMilliseconds;
        VoiceMetrics.Record(stage, engine, milliseconds);
        await SendAsync(VoiceConversationEvents.Timing, new VoiceTimingEvent(turn.TurnId, stage, milliseconds)).ConfigureAwait(false);
    }

    private async Task<bool> MinutesExhaustedAsync(CancellationToken cancellationToken)
        => await _deps.Activity.GetSecondsAsync(
            _tenantId, _userId, SpendCalendar.DayOf(_deps.Clock.GetUtcNow()), cancellationToken).ConfigureAwait(false)
            >= _limits.DailyMinutesPerUser * 60L;

    private string MinutesMessage()
        => string.Create(
            CultureInfo.InvariantCulture,
            $"The limit of {_limits.DailyMinutesPerUser} voice minutes per day was reached. Type the message or try tomorrow.");

    private Task RefusedAsync(VoiceRefusedException refused, string? turnId)
        => ErrorAsync(CodeOf(refused.Reason), refused.Message, turnId, refused.Limit, refused.Actual);

    private Task ErrorAsync(string code, string message, string? turnId, long? limit = null, long? actual = null)
        => SendAsync(VoiceConversationEvents.Error, new VoiceErrorEvent(code, message) { TurnId = turnId, Limit = limit, Actual = actual });

    private async Task SendAsync(string method, object payload)
    {
        if (Ended)
            return;

        try
        {
            await _sink.SendAsync(method, payload, _token).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _deps.Logger?.LogDebug(exception, "A voice event could not be sent.");
        }
    }

    private static byte[] ToWav(byte[] pcm)
    {
        var wav = new byte[44 + pcm.Length];
        "RIFF"u8.CopyTo(wav);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(4), 36 + pcm.Length);
        "WAVEfmt "u8.CopyTo(wav.AsSpan(8));
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(16), 16);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(20), 1);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(22), VoiceAudio.StreamingChannels);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(24), VoiceAudio.StreamingSampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(28), BytesPerSecond);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(32), VoiceAudio.StreamingChannels * VoiceAudio.StreamingBitsPerSample / 8);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(34), VoiceAudio.StreamingBitsPerSample);
        "data"u8.CopyTo(wav.AsSpan(36));
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(40), pcm.Length);
        pcm.CopyTo(wav, 44);
        return wav;
    }

    private sealed class Utterance(string turnId)
    {
        public string TurnId { get; } = turnId;
        public MemoryStream Pcm { get; } = new();
        public double Seconds => (double)Pcm.Length / BytesPerSecond;
        public bool Dropped { get; set; }
        public bool BatchOnly { get; set; }
        public long EndedAt { get; set; }
        public DateOnly Day { get; set; }
        public long ChargedSeconds { get; set; }
    }

    private sealed class Reply(Guid runId, string? turnId, Utterance? turn)
    {
        public Guid RunId { get; } = runId;
        public string? TurnId { get; } = turnId;
        public Utterance? Turn { get; } = turn;
        public int Segments { get; set; }
        public int SpokenCharacters { get; set; }
        public bool RestNotRead { get; set; }
        public bool HeardFirstToken { get; set; }
    }
}
