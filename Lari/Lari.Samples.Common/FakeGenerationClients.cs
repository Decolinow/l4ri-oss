using System.Text;
using Lari.AI.Core.Generation.Domain;
using Lari.AI.Core.Generation.Ports;

namespace Lari.Samples.Common;

/// <summary>Small deterministic media payloads the fake generation clients return. Fixed bytes, no media library.</summary>
public static class FakeMedia
{
    /// <summary>The media type of <see cref="SilentWav"/>.</summary>
    public const string WavContentType = "audio/wav";

    /// <summary>The media type of <see cref="MinimalMp4"/>.</summary>
    public const string Mp4ContentType = "video/mp4";

    /// <summary>The media type of <see cref="FixedSrt"/> bytes.</summary>
    public const string SrtContentType = "application/x-subrip";

    /// <summary>A valid 16-bit mono 8 kHz WAV of silence, <paramref name="milliseconds"/> long (default 100 ms).</summary>
    public static byte[] SilentWav(int milliseconds = 100)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(milliseconds, 1);
        const int sampleRate = 8000;
        var dataLength = sampleRate * 2 * milliseconds / 1000;
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.ASCII, leaveOpen: true);
        writer.Write("RIFF"u8);
        writer.Write(36 + dataLength);
        writer.Write("WAVE"u8);
        writer.Write("fmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(sampleRate);
        writer.Write(sampleRate * 2);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(dataLength);
        writer.Write(new byte[dataLength]);
        writer.Flush();
        return stream.ToArray();
    }

    /// <summary>
    /// A fixed blob that starts with a valid MP4 <c>ftyp</c> box and carries no frames. It identifies as MP4 to a file
    /// sniffer and is not playable; it stands in for a rendered video.
    /// </summary>
    public static byte[] MinimalMp4()
    {
        byte[] ftyp =
        [
            0x00, 0x00, 0x00, 0x18,
            (byte)'f', (byte)'t', (byte)'y', (byte)'p',
            (byte)'i', (byte)'s', (byte)'o', (byte)'m',
            0x00, 0x00, 0x02, 0x00,
            (byte)'i', (byte)'s', (byte)'o', (byte)'m',
            (byte)'m', (byte)'p', (byte)'4', (byte)'1'
        ];
        return ftyp;
    }

    /// <summary>A fixed two-cue SRT subtitle file.</summary>
    public static byte[] FixedSrt()
        => Encoding.UTF8.GetBytes("1\n00:00:00,000 --> 00:00:01,000\nHello from the sample.\n\n2\n00:00:01,000 --> 00:00:02,000\nThis audio is synthetic.\n");

    /// <summary>A fixed one-pixel PNG, used as a thumbnail or portrait.</summary>
    public static byte[] TinyPng()
        => Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR4nGNgYGD4DwABBAEAfbLI3wAAAABJRU5ErkJggg==");
}

/// <summary>A fake <see cref="ISpeechSynthesisClient"/> that returns a silent WAV and metered character usage.</summary>
public sealed class FakeSpeechSynthesisClient : ISpeechSynthesisClient
{
    private readonly List<SpeechSynthesisRequest> _requests = [];

    /// <summary>The provider name reported on results.</summary>
    public const string ProviderName = "fake-speech";

    /// <summary>Every request received, in order.</summary>
    public IReadOnlyList<SpeechSynthesisRequest> Requests
    {
        get
        {
            lock (_requests)
            {
                return _requests.ToArray();
            }
        }
    }

    /// <inheritdoc />
    public Task<SpeechSynthesisResult> SynthesizeAsync(SpeechSynthesisRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_requests)
        {
            _requests.Add(request);
        }

        return Task.FromResult(new SpeechSynthesisResult(
            StorageKey: string.Empty,
            ContentType: FakeMedia.WavContentType,
            ProviderName: ProviderName,
            ModelId: request.ModelId ?? "fake-tts-1",
            Content: FakeMedia.SilentWav(),
            ProviderRequestId: $"speech-{request.Text.Length}",
            DurationSeconds: 1,
            Usage: new GenerationUsage(Characters: request.Text.Length, DurationSeconds: 1)));
    }
}

/// <summary>A fake <see cref="IVoiceDesignClient"/>: two fixed previews, then a voice for the preview that was chosen.</summary>
public sealed class FakeVoiceDesignClient : IVoiceDesignClient
{
    /// <summary>The provider name reported on results.</summary>
    public const string ProviderName = "fake-voice-design";

    private int _designCalls;
    private int _createCalls;

    /// <summary>How many times <see cref="DesignAsync"/> was called.</summary>
    public int DesignCalls => Volatile.Read(ref _designCalls);

    /// <summary>How many times <see cref="CreateVoiceAsync"/> was called (a voice is created only after a human picks).</summary>
    public int CreateCalls => Volatile.Read(ref _createCalls);

    /// <inheritdoc />
    public Task<VoiceDesignResult> DesignAsync(VoiceDesignRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        Interlocked.Increment(ref _designCalls);
        var previews = new[] { "preview-1", "preview-2" }
            .Select(id => new VoiceDesignPreview(id, FakeMedia.SilentWav(), FakeMedia.WavContentType, 0.1, "en"))
            .ToList();
        return Task.FromResult(new VoiceDesignResult(
            previews, request.PreviewText ?? "Hello from the sample.", ProviderName, request.ModelId ?? "fake-design-1"));
    }

    /// <inheritdoc />
    public Task<VoiceCreationResult> CreateVoiceAsync(VoiceCreationRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        Interlocked.Increment(ref _createCalls);
        return Task.FromResult(new VoiceCreationResult(
            $"voice-{request.GeneratedVoiceId}", request.Name, PreviewUrl: null, ProviderName));
    }
}

/// <summary>
/// A fake <see cref="IVoiceCloningClient"/> that keeps clones in memory. Examples that gate cloning behind consent
/// assert <see cref="CloneCalls"/> is zero until consent is given.
/// </summary>
public sealed class FakeVoiceCloningClient : IVoiceCloningClient
{
    /// <summary>The provider name reported on results.</summary>
    public const string ProviderName = "fake-voice-cloning";

    private readonly object _gate = new();
    private readonly Dictionary<string, (VoiceProfileLibraryEntry Entry, VoiceProfileReferenceAudio Audio)> _profiles = [];
    private int _cloneCalls;

    /// <summary>How many times <see cref="CloneAsync"/> was called.</summary>
    public int CloneCalls => Volatile.Read(ref _cloneCalls);

    /// <inheritdoc />
    public Task<VoiceCloningResult> CloneAsync(VoiceCloningRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var number = Interlocked.Increment(ref _cloneCalls);
        var id = $"cloned-voice-{number:D4}";
        lock (_gate)
        {
            _profiles[id] = (
                new VoiceProfileLibraryEntry(id, request.Name, "cloned", request.Language, request.ReferenceText, request.Instructions, "fake-clone-1"),
                new VoiceProfileReferenceAudio(request.ReferenceAudio, request.ReferenceAudioContentType));
        }

        return Task.FromResult(new VoiceCloningResult(id, request.Name, ProviderName, "fake-clone-1"));
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<VoiceProfileLibraryEntry>> ListProfilesAsync(CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<VoiceProfileLibraryEntry>>(
                _profiles.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => pair.Value.Entry).ToList());
        }
    }

    /// <inheritdoc />
    public Task<VoiceProfileReferenceAudio> GetReferenceAudioAsync(string voiceProfileId, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            return _profiles.TryGetValue(voiceProfileId, out var profile)
                ? Task.FromResult(profile.Audio)
                : throw new KeyNotFoundException($"No voice profile '{voiceProfileId}'.");
        }
    }
}

/// <summary>
/// A fake submit, check and fetch client for the long-running job pattern of
/// <see cref="IAsyncGenerationClient{TRequest, TResult}"/>. A job reports <see cref="GenerationJobState.InProgress"/>
/// for the first <c>pendingStatusChecks</c> status calls and <see cref="GenerationJobState.Completed"/> afterwards, so
/// the example's polling code is exercised. Set <c>failureCode</c> to end the job as failed instead. It keeps its state
/// per job id, like a provider does, and implements cancellation.
/// </summary>
/// <typeparam name="TRequest">The request type of the synchronous client.</typeparam>
/// <typeparam name="TResult">The result type of the synchronous client.</typeparam>
public sealed class FakeAsyncGenerationClient<TRequest, TResult>
    : IAsyncGenerationClient<TRequest, TResult>, ICancelableGenerationClient
{
    private readonly Func<TRequest, TResult> _produce;
    private readonly int _pendingStatusChecks;
    private readonly string? _failureCode;
    private readonly object _gate = new();
    private readonly Dictionary<string, Job> _jobs = [];
    private readonly Dictionary<string, string> _keys = [];
    private int _submitted;

    /// <summary>Creates a client whose jobs finish after <paramref name="pendingStatusChecks"/> in-progress answers.</summary>
    /// <param name="produce">Builds the result of a completed job from its request.</param>
    /// <param name="pendingStatusChecks">How many status calls answer in progress before the job ends. Zero ends on the first check.</param>
    /// <param name="providerName">The provider name on handles.</param>
    /// <param name="failureCode">When set, the job ends as <see cref="GenerationJobState.Failed"/> with this code instead of completing.</param>
    public FakeAsyncGenerationClient(
        Func<TRequest, TResult> produce,
        int pendingStatusChecks = 2,
        string providerName = "fake-async",
        string? failureCode = null)
    {
        ArgumentNullException.ThrowIfNull(produce);
        ArgumentOutOfRangeException.ThrowIfNegative(pendingStatusChecks);
        _produce = produce;
        _pendingStatusChecks = pendingStatusChecks;
        ProviderName = providerName;
        _failureCode = failureCode;
    }

    /// <summary>The provider name on handles.</summary>
    public string ProviderName { get; }

    /// <summary>How many jobs were actually created (a repeated idempotency key does not create another).</summary>
    public int SubmittedJobs
    {
        get
        {
            lock (_gate)
            {
                return _submitted;
            }
        }
    }

    /// <summary>How many status calls the job of <paramref name="handle"/> has received.</summary>
    public int StatusCalls(GenerationJobHandle handle)
    {
        ArgumentNullException.ThrowIfNull(handle);
        lock (_gate)
        {
            return _jobs.TryGetValue(handle.ProviderRequestId, out var job) ? job.StatusCalls : 0;
        }
    }

    /// <inheritdoc />
    public Task<GenerationJobHandle> SubmitAsync(
        TRequest request, string? idempotencyKey = null, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            if (idempotencyKey is not null && _keys.TryGetValue(idempotencyKey, out var existingId))
            {
                return Task.FromResult(new GenerationJobHandle(existingId, ProviderName));
            }

            var id = $"job-{++_submitted:D4}";
            _jobs[id] = new Job(request);
            if (idempotencyKey is not null)
            {
                _keys[idempotencyKey] = id;
            }

            return Task.FromResult(new GenerationJobHandle(id, ProviderName));
        }
    }

    /// <inheritdoc />
    public Task<GenerationJobStatus> GetStatusAsync(GenerationJobHandle handle, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(handle);
        lock (_gate)
        {
            var job = Find(handle);
            job.StatusCalls++;
            return Task.FromResult(StatusOf(job));
        }
    }

    /// <inheritdoc />
    public Task<TResult> GetResultAsync(GenerationJobHandle handle, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(handle);
        lock (_gate)
        {
            var job = Find(handle);
            if (StatusOf(job).State != GenerationJobState.Completed)
            {
                throw new InvalidOperationException($"Job '{handle.ProviderRequestId}' is not completed.");
            }

            return Task.FromResult(_produce(job.Request));
        }
    }

    /// <inheritdoc />
    public Task CancelAsync(GenerationJobHandle handle, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(handle);
        lock (_gate)
        {
            Find(handle).Cancelled = true;
        }

        return Task.CompletedTask;
    }

    private Job Find(GenerationJobHandle handle)
        => _jobs.TryGetValue(handle.ProviderRequestId, out var job)
            ? job
            : throw new KeyNotFoundException($"No job '{handle.ProviderRequestId}'.");

    private GenerationJobStatus StatusOf(Job job)
    {
        if (job.Cancelled)
        {
            return new GenerationJobStatus(GenerationJobState.Failed, "cancelled", "The job was cancelled.");
        }

        if (job.StatusCalls <= _pendingStatusChecks)
        {
            return new GenerationJobStatus(
                GenerationJobState.InProgress, Note: $"check {job.StatusCalls} of {_pendingStatusChecks}");
        }

        return _failureCode is null
            ? new GenerationJobStatus(GenerationJobState.Completed)
            : new GenerationJobStatus(GenerationJobState.Failed, _failureCode, "The fake job failed on purpose.");
    }

    private sealed class Job(TRequest request)
    {
        public TRequest Request { get; } = request;

        public int StatusCalls { get; set; }

        public bool Cancelled { get; set; }
    }
}

/// <summary>
/// A fake talking-avatar client returning a fixed MP4 blob with a thumbnail and subtitles. It supports both the
/// synchronous <see cref="ITalkingAvatarGenerationClient"/> call and the submit, check and fetch pattern; the latter is
/// <see cref="Jobs"/>, a <see cref="FakeAsyncGenerationClient{TRequest, TResult}"/> you can inspect.
/// </summary>
public sealed class FakeTalkingAvatarClient
    : ITalkingAvatarGenerationClient, IAsyncGenerationClient<TalkingAvatarGenerationRequest, TalkingAvatarGenerationResult>, ICancelableGenerationClient
{
    /// <summary>The provider name reported on results.</summary>
    public const string ProviderName = "fake-avatar";

    /// <summary>Creates the client; submitted jobs finish after <paramref name="pendingStatusChecks"/> in-progress answers.</summary>
    public FakeTalkingAvatarClient(int pendingStatusChecks = 2)
    {
        Jobs = new FakeAsyncGenerationClient<TalkingAvatarGenerationRequest, TalkingAvatarGenerationResult>(
            Produce, pendingStatusChecks, ProviderName);
    }

    /// <summary>The job engine behind the submit, check and fetch calls.</summary>
    public FakeAsyncGenerationClient<TalkingAvatarGenerationRequest, TalkingAvatarGenerationResult> Jobs { get; }

    /// <inheritdoc />
    public Task<TalkingAvatarGenerationResult> GenerateAsync(
        TalkingAvatarGenerationRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (TalkingAvatarGenerationRequestValidator.Validate(request) is { } problem)
        {
            throw new ArgumentException(problem, nameof(request));
        }

        return Task.FromResult(Produce(request));
    }

    /// <inheritdoc />
    public Task<GenerationJobHandle> SubmitAsync(
        TalkingAvatarGenerationRequest request, string? idempotencyKey = null, CancellationToken cancellationToken = default)
        => Jobs.SubmitAsync(request, idempotencyKey, cancellationToken);

    /// <inheritdoc />
    public Task<GenerationJobStatus> GetStatusAsync(GenerationJobHandle handle, CancellationToken cancellationToken = default)
        => Jobs.GetStatusAsync(handle, cancellationToken);

    /// <inheritdoc />
    public Task<TalkingAvatarGenerationResult> GetResultAsync(GenerationJobHandle handle, CancellationToken cancellationToken = default)
        => Jobs.GetResultAsync(handle, cancellationToken);

    /// <inheritdoc />
    public Task CancelAsync(GenerationJobHandle handle, CancellationToken cancellationToken = default)
        => Jobs.CancelAsync(handle, cancellationToken);

    private static TalkingAvatarGenerationResult Produce(TalkingAvatarGenerationRequest request)
        => new(
            new GeneratedTalkingAvatar(
                FakeMedia.MinimalMp4(),
                FakeMedia.Mp4ContentType,
                DurationSeconds: 2,
                ProviderRequestId: "avatar-fixed",
                Thumbnail: FakeMedia.TinyPng(),
                ThumbnailContentType: "image/png",
                Subtitle: request.GenerateCaptions ? FakeMedia.FixedSrt() : null,
                SubtitleContentType: request.GenerateCaptions ? FakeMedia.SrtContentType : null,
                Usage: new GenerationUsage(DurationSeconds: 2)),
            ProviderName,
            request.Engine ?? "fake-avatar-1");
}
