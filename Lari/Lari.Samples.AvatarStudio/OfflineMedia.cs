using System.Text.Json;
using Lari.AI.Core.Generation.Domain;
using Lari.AI.Core.Generation.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.Samples.Common;
using Microsoft.Extensions.DependencyInjection;

namespace Lari.Samples.AvatarStudio;

/// <summary>
/// An offline stand-in for the provider side of a talking-avatar job. A real provider keeps a job on its own servers, so a
/// new client (or a new process) can check and fetch a job another client submitted. This class gets the same property from a
/// small state file: the job list, the idempotency keys and how many times each job was checked live in the file, and the
/// client itself keeps no state. A job reports <c>InProgress</c> for its first few checks and <c>Completed</c> afterwards.
/// </summary>
public sealed class FileBackedAvatarClient
    : ITalkingAvatarGenerationClient, IAsyncGenerationClient<TalkingAvatarGenerationRequest, TalkingAvatarGenerationResult>
{
    /// <summary>The provider name on handles.</summary>
    public const string ProviderName = "fake-avatar";

    private static readonly object FileGate = new();
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private readonly string _stateFile;
    private readonly int _pendingStatusChecks;
    private readonly FakeTalkingAvatarClient _renderer = new(pendingStatusChecks: 0);
    private readonly List<string?> _idempotencyKeys = [];

    /// <summary>Creates a client over the state file (created when missing).</summary>
    /// <param name="stateFile">The file that holds the provider-side job state.</param>
    /// <param name="pendingStatusChecks">How many checks answer in progress before a job completes.</param>
    public FileBackedAvatarClient(string stateFile, int pendingStatusChecks = 3)
    {
        _stateFile = stateFile;
        _pendingStatusChecks = pendingStatusChecks;
    }

    /// <summary>How many submit calls this client instance received.</summary>
    public int SubmitCalls
    {
        get
        {
            lock (_idempotencyKeys)
            {
                return _idempotencyKeys.Count;
            }
        }
    }

    /// <summary>The idempotency key of each submit call this instance received, in order.</summary>
    public IReadOnlyList<string?> IdempotencyKeys
    {
        get
        {
            lock (_idempotencyKeys)
            {
                return _idempotencyKeys.ToArray();
            }
        }
    }

    /// <summary>How many distinct jobs exist in the state file (a repeated key does not add one).</summary>
    public int JobCount => Read().Jobs.Count;

    /// <inheritdoc />
    public Task<TalkingAvatarGenerationResult> GenerateAsync(
        TalkingAvatarGenerationRequest request, CancellationToken cancellationToken = default)
        => _renderer.GenerateAsync(request, cancellationToken);

    /// <inheritdoc />
    public Task<GenerationJobHandle> SubmitAsync(
        TalkingAvatarGenerationRequest request, string? idempotencyKey = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        lock (_idempotencyKeys)
        {
            _idempotencyKeys.Add(idempotencyKey);
        }

        lock (FileGate)
        {
            var state = Read();
            if (idempotencyKey is not null && state.Keys.TryGetValue(idempotencyKey, out var existing))
            {
                return Task.FromResult(HandleOf(existing));
            }

            var id = $"avatar-job-{state.Jobs.Count + 1:D4}";
            state.Jobs[id] = new JobState { Captions = request.GenerateCaptions };
            if (idempotencyKey is not null)
            {
                state.Keys[idempotencyKey] = id;
            }

            Write(state);
            return Task.FromResult(HandleOf(id));
        }
    }

    /// <inheritdoc />
    public Task<GenerationJobStatus> GetStatusAsync(GenerationJobHandle handle, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(handle);
        lock (FileGate)
        {
            var state = Read();
            var job = Find(state, handle);
            job.StatusCalls++;
            Write(state);
            return Task.FromResult(job.StatusCalls <= _pendingStatusChecks
                ? new GenerationJobStatus(GenerationJobState.InProgress, Note: $"check {job.StatusCalls} of {_pendingStatusChecks}")
                : new GenerationJobStatus(GenerationJobState.Completed));
        }
    }

    /// <inheritdoc />
    public Task<TalkingAvatarGenerationResult> GetResultAsync(GenerationJobHandle handle, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(handle);
        bool captions;
        lock (FileGate)
        {
            var job = Find(Read(), handle);
            if (job.StatusCalls <= _pendingStatusChecks)
            {
                throw new InvalidOperationException($"Job '{handle.ProviderRequestId}' is not completed.");
            }

            captions = job.Captions;
        }

        // The fake provider renders a fixed video; a real one renders from the stored request.
        return _renderer.GenerateAsync(
            new TalkingAvatarGenerationRequest(
                Image: FakeMedia.TinyPng(), ImageContentType: "image/png",
                Audio: FakeMedia.SilentWav(), AudioContentType: FakeMedia.WavContentType, GenerateCaptions: captions),
            cancellationToken);
    }

    private static GenerationJobHandle HandleOf(string id)
        => new(id, ProviderName, "fake-avatar-1", new Dictionary<string, string> { ["statusUrl"] = $"https://provider.invalid/jobs/{id}" });

    private static JobState Find(State state, GenerationJobHandle handle)
        => state.Jobs.TryGetValue(handle.ProviderRequestId, out var job)
            ? job
            : throw new KeyNotFoundException($"No job '{handle.ProviderRequestId}'.");

    private State Read()
        => File.Exists(_stateFile)
            ? JsonSerializer.Deserialize<State>(File.ReadAllText(_stateFile), Json) ?? new State()
            : new State();

    private void Write(State state)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_stateFile))!);
        File.WriteAllText(_stateFile, JsonSerializer.Serialize(state, Json));
    }

    private sealed class State
    {
        public Dictionary<string, string> Keys { get; set; } = [];

        public Dictionary<string, JobState> Jobs { get; set; } = [];
    }

    private sealed class JobState
    {
        public int StatusCalls { get; set; }

        public bool Captions { get; set; }
    }
}

/// <summary>The four offline clients one run uses, kept so a test can inspect what they were asked.</summary>
public sealed class OfflineMediaBackend
{
    /// <summary>The module name the offline factories register under.</summary>
    public const string ModuleName = "fake-media";

    /// <summary>Creates the backend. The avatar job state lives under <paramref name="stateDirectory"/>.</summary>
    public OfflineMediaBackend(string stateDirectory, int pendingStatusChecks = 3)
    {
        Avatar = new FileBackedAvatarClient(Path.Combine(stateDirectory, "provider-jobs.json"), pendingStatusChecks);
    }

    /// <summary>The speech client.</summary>
    public FakeSpeechSynthesisClient Speech { get; } = new();

    /// <summary>The voice design client.</summary>
    public FakeVoiceDesignClient Design { get; } = new();

    /// <summary>The voice cloning client.</summary>
    public FakeVoiceCloningClient Cloning { get; } = new();

    /// <summary>The talking-avatar client.</summary>
    public FileBackedAvatarClient Avatar { get; }
}

/// <summary>Registers the offline fakes behind the tenant-aware providers of Core, as a real adapter package would.</summary>
public static class OfflineMediaExtensions
{
    /// <summary>
    /// Registers the module <c>fake-media</c> and one factory per generation port. The module declares one parameter with a
    /// default, because a tenant-aware provider returns no client for a module whose resolved configuration is empty.
    /// </summary>
    public static IServiceCollection AddOfflineMedia(this IServiceCollection services, OfflineMediaBackend backend)
    {
        ArgumentNullException.ThrowIfNull(backend);
        services.AddSingleton(new ModuleDescriptor(OfflineMediaBackend.ModuleName, ModuleCategory.ModelProvider, "Offline fake media")
        {
            Parameters =
            [
                new ModuleParameterDefinition("Mode", "Mode", "Always offline.", IsRequired: false, IsSecret: false, DefaultValue: "offline") { Type = ModuleParameterType.Enum, AllowedValues = [new("offline")] }
            ]
        });
        services.AddSingleton<ISpeechSynthesisClientFactory>(new Factory<ISpeechSynthesisClient>(backend.Speech));
        services.AddSingleton<IVoiceDesignClientFactory>(new DesignFactory(backend.Design));
        services.AddSingleton<IVoiceCloningClientFactory>(new CloningFactory(backend.Cloning));
        services.AddSingleton<ITalkingAvatarGenerationClientFactory>(new AvatarFactory(backend.Avatar));
        return services;
    }

    private sealed class Factory<TClient>(TClient client) : ISpeechSynthesisClientFactory
        where TClient : ISpeechSynthesisClient
    {
        public string ModuleName => OfflineMediaBackend.ModuleName;

        public ISpeechSynthesisClient CreateClient(string moduleName, IReadOnlyDictionary<string, string> config) => client;
    }

    private sealed class DesignFactory(IVoiceDesignClient client) : IVoiceDesignClientFactory
    {
        public string ModuleName => OfflineMediaBackend.ModuleName;

        public IVoiceDesignClient CreateClient(string moduleName, IReadOnlyDictionary<string, string> config) => client;
    }

    private sealed class CloningFactory(IVoiceCloningClient client) : IVoiceCloningClientFactory
    {
        public string ModuleName => OfflineMediaBackend.ModuleName;

        public IVoiceCloningClient CreateClient(string moduleName, IReadOnlyDictionary<string, string> config) => client;
    }

    private sealed class AvatarFactory(ITalkingAvatarGenerationClient client) : ITalkingAvatarGenerationClientFactory
    {
        public string ModuleName => OfflineMediaBackend.ModuleName;

        public ITalkingAvatarGenerationClient CreateClient(string moduleName, IReadOnlyDictionary<string, string> config) => client;
    }
}
