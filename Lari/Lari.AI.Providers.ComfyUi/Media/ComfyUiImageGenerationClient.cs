using System.Security.Cryptography;
using System.Net.WebSockets;
using System.Text;
using System.Text.RegularExpressions;
using Lari.AI.Core.Generation.Domain;
using Lari.AI.Core.Generation.Ports;
using Lari.AI.Providers.ComfyUi.Concurrency;
using Lari.AI.Providers.ComfyUi.Configuration;
using Lari.AI.Providers.ComfyUi.Exceptions;
using Lari.AI.Providers.ComfyUi.Http;
using Lari.AI.Providers.ComfyUi.Workflow;

namespace Lari.AI.Providers.ComfyUi.Media;

/// <summary>What <see cref="ComfyUiImageGenerationClient.CancelAsync"/> did.</summary>
public enum ComfyUiCancelOutcome
{
    /// <summary>The job was pending and was removed from the queue.</summary>
    RemovedFromQueue,

    /// <summary>The job was running, the host allows interrupts, and the interrupt was sent.</summary>
    Interrupted,

    /// <summary>The job is running but interrupts are not allowed by the host, so nothing was stopped.</summary>
    RunningNotInterrupted,

    /// <summary>The job already finished; nothing was cancelled.</summary>
    AlreadyFinished,

    /// <summary>The server does not know the job (it never arrived, or the server restarted); nothing was cancelled.</summary>
    NotFound
}

/// <summary>
/// Image generation on a local ComfyUI server. Each job renders the operator-approved workflow template with typed
/// values, submits it once with its own <c>prompt_id</c>, polls <c>/history/{prompt_id}</c> until the deadline (counted from
/// the moment the job has a slot) and
/// downloads the output through <c>/view</c>, always from the configured BaseUrl.
/// <para>
/// The restart-safe calls (<see cref="IAsyncGenerationClient{TRequest, TResult}"/>) let the caller keep the
/// <see cref="GenerationJobHandle"/> (the <c>prompt_id</c>) right after the submit is accepted: after a crash the job is
/// looked up in the history by that id and never generated again. A timeout surfaces as a
/// <see cref="ComfyUiException"/> with <see cref="ComfyUiException.Handle"/> set, to be reconciled the same way.
/// </para>
/// </summary>
public sealed class ComfyUiImageGenerationClient : IImageGenerationClient, IImageEditingClient, IAsyncGenerationClient<ImageGenerationRequest, ImageGenerationResult>, IGenerationQueueStatus
{
    private readonly ComfyUiOptions _options;
    private readonly ComfyUiHostPolicy _policy;
    private readonly ComfyUiProfile _default;
    private readonly IReadOnlyDictionary<string, ComfyUiProfile> _profiles;
    private readonly ComfyUiWorkflowTemplate? _multiReferenceTemplate;
    private readonly ComfyUiWorkflowTemplate? _inpaintTemplate;
    private readonly Func<Uri, CancellationToken, Task<WebSocket>>? _connectEvents;
    private const string MaskRole = "mask";
    private readonly ComfyUiRequestSender _sender;
    private readonly ComfyUiApi _api;
    private readonly ComfyUiConcurrencyGate _gate;
    private readonly TimeProvider _time;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly Func<long> _seedSource;
    private readonly string _hostKey;
    private readonly string _clientId = $"lari-{Guid.NewGuid():N}";
    private readonly TimeSpan _timeout;
    private readonly TimeSpan _queueWait;
    private readonly TimeSpan _pollInterval;
    private readonly int _hostLimit;
    private readonly int _scopeLimit;
    private readonly string _scope;
    private readonly string _scopeFingerprint;
    private readonly int _maxQueueDepth;
    private readonly long _maxDownloadBytes;

    private sealed record PlannedRequest(
        ComfyUiWorkflowTemplate Template,
        ComfyUiRenderValues Values,
        int Count,
        IReadOnlyList<(ReferenceAsset Asset, string Extension)> Uploads,
        bool HasMask,
        IReadOnlyList<ImageModelAdapter>? ModelAdapters,
        IReadOnlyList<string> Warnings,
        string TemplateId);

    /// <summary>
    /// Creates the client. The BaseUrl (which must be on the host allowlist) and the template are validated here, so a
    /// client that exists is safe to use; a failure is permanent and nothing was sent to the server.
    /// </summary>
    public ComfyUiImageGenerationClient(
        ComfyUiOptions options, ComfyUiHostPolicy policy, HttpClient httpClient, ComfyUiConcurrencyGate? gate = null)
        : this(EnforceAllowlist(options, policy), policy, httpClient, gate, null, null, null)
    {
    }

    private static ComfyUiOptions EnforceAllowlist(ComfyUiOptions options, ComfyUiHostPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(policy);
        ComfyUiImageGenerationClientFactory.EnsureAllowed(options.BaseUrl, policy);
        return options;
    }

    internal ComfyUiImageGenerationClient(
        ComfyUiOptions options,
        ComfyUiHostPolicy policy,
        HttpClient httpClient,
        ComfyUiConcurrencyGate? gate,
        TimeProvider? timeProvider,
        Func<TimeSpan, CancellationToken, Task>? delay,
        Func<long>? seedSource,
        Func<Uri, CancellationToken, Task<WebSocket>>? connectEvents = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(httpClient);
        _options = options;
        _policy = policy;
        _gate = gate ?? ComfyUiConcurrencyGate.Shared;
        _time = timeProvider ?? TimeProvider.System;
        _delay = delay ?? ((span, token) => Task.Delay(span, _time, token));
        _seedSource = seedSource ?? (() => RandomNumberGenerator.GetInt32(int.MaxValue) * 2_097_152L + RandomNumberGenerator.GetInt32(2_097_152));

        var baseUrl = ComfyUiBaseUrl.Parse(options.BaseUrl, policy.PrivateHostNames);
        _hostKey = ComfyUiBaseUrl.HostKey(baseUrl);
        _connectEvents = connectEvents;
        _default = ComfyUiProfile.Default(options, policy);
        _profiles = ComfyUiProfile.Named(options, policy, _default);
        if (!string.IsNullOrWhiteSpace(options.MultiReferenceWorkflowTemplate))
        {
            _multiReferenceTemplate = ComfyUiWorkflowTemplate.Parse(options.MultiReferenceWorkflowTemplate, policy);
            if (_multiReferenceTemplate.ReferenceCount < 2)
            {
                throw new ComfyUiException(
                    "MultiReferenceWorkflowTemplate must use {{reference_image_1}}, {{reference_image_2}} and {{denoise}}.",
                    ComfyUiErrorCategory.InvalidWorkflow);
            }
        }

        if (!string.IsNullOrWhiteSpace(options.InpaintWorkflowTemplate))
        {
            _inpaintTemplate = ComfyUiWorkflowTemplate.Parse(options.InpaintWorkflowTemplate, policy);
            if (!_inpaintTemplate.Uses("mask_image"))
            {
                throw new ComfyUiException(
                    "InpaintWorkflowTemplate must use {{reference_image_1}}, {{mask_image}} and {{denoise}}.",
                    ComfyUiErrorCategory.InvalidWorkflow);
            }
        }

        _timeout = TimeSpan.FromSeconds(Math.Clamp(options.TimeoutSeconds, 1, Math.Max(1, policy.MaxTimeoutSeconds)));
        _queueWait = options.QueueWaitSeconds > 0
            ? TimeSpan.FromSeconds(Math.Clamp(options.QueueWaitSeconds, 1, Math.Max(1, policy.MaxTimeoutSeconds)))
            : _timeout;
        _pollInterval = TimeSpan.FromSeconds(Math.Clamp(options.PollIntervalSeconds, 0, 60));
        _hostLimit = Math.Max(1, policy.MaxConcurrency);
        _scopeLimit = Math.Clamp(options.MaxConcurrency, 1, _hostLimit);
        _maxQueueDepth = Math.Clamp(options.MaxQueueDepth, 1, Math.Max(1, policy.MaxQueueDepth));
        _maxDownloadBytes = Math.Clamp(options.MaxDownloadBytes, 1, Math.Max(1, policy.MaxDownloadBytes));
        _scope = options.Scope ?? string.Empty;
        _scopeFingerprint = CalculateScopeFingerprint(_hostKey, _scope);
        var requestTimeout = TimeSpan.FromSeconds(Math.Clamp(options.RequestTimeoutSeconds, 1, 300));
        _sender = new ComfyUiRequestSender(options, baseUrl, httpClient, _delay);
        _api = new ComfyUiApi(_sender, requestTimeout);
        _downloader = new ComfyUiImageDownloader(_sender, _maxDownloadBytes, requestTimeout > TimeSpan.FromSeconds(60) ? requestTimeout : TimeSpan.FromSeconds(60));
    }

    private readonly ComfyUiImageDownloader _downloader;

    /// <inheritdoc />
    public async Task<ImageGenerationResult> GenerateAsync(ImageGenerationRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Count > 1 && request.Count <= _policy.MaxImageCount && !SelectTemplate(request).Template.Uses("count"))
        {
            // A workflow without a batch marker renders one image per job: run the images one after the other.
            return await GenerateOneByOneAsync(request, cancellationToken).ConfigureAwait(false);
        }

        var plan = Plan(request);
        var started = _time.GetTimestamp();
        var budget = _queueWait;
        TimeSpan Remaining() => budget - _time.GetElapsedTime(started);

        // The wait for a slot has its own deadline. Once the job has a slot, a fresh deadline covers the queue check, the
        // submit, every history poll and every download, so waiting behind other jobs never eats the time to run.
        // Each HTTP call also has its own, shorter timeout.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_queueWait);
        var token = deadline.Token;
        GenerationJobHandle? handle = null;
        string? referenceId = null;
        var trace = new QueueTrace();
        ComfyUiEventListener? events = null;
        try
        {
            using var slot = await _gate.AcquireAsync(_hostKey, _hostLimit, _scope, _scopeLimit, Remaining(), token).ConfigureAwait(false);
            started = _time.GetTimestamp();
            budget = _timeout;
            deadline.CancelAfter(_timeout);
            try
            {
                await EnsureQueueCapacityAsync(token).ConfigureAwait(false);
                await EnsurePersonaLoraAsync(plan, token).ConfigureAwait(false);
                var promptId = NewPromptId();
                if (plan.Uploads.Count > 0)
                {
                    referenceId = promptId;
                }

                var names = await UploadAsync(plan, promptId, token).ConfigureAwait(false);
                var graph = Render(plan, names, promptId);
                if (_connectEvents is not null)
                {
                    // Opened before the submit, so the end of a short job is not missed.
                    events = await ComfyUiEventListener.TryStartAsync(_connectEvents, EventsUri(), promptId, token).ConfigureAwait(false);
                }
                var modelId = plan.Template.ResolveModelId(plan.Values.Checkpoint);
                try
                {
                    handle = await SubmitCoreAsync(graph, plan, promptId, modelId, token).ConfigureAwait(false);
                }
                catch (ComfyUiException exception) when (exception.Handle is not null)
                {
                    handle = exception.Handle;
                    throw;
                }

                var result = await WaitForResultAsync(
                    handle, plan.Count, modelId, Remaining, trace, events, token).ConfigureAwait(false);
                return plan.Warnings.Count == 0 ? result : result with { Warnings = [.. result.Warnings, .. plan.Warnings] };
            }
            catch (Exception exception) when (handle is not null && !JobIsOver(exception))
            {
                // Stop the remote work before the slot is released, so an abandoned job does not keep the GPU busy.
                await BestEffortCancelAsync(handle).ConfigureAwait(false);
                throw;
            }
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            var failure = new ComfyUiException(
                "The ComfyUI job did not finish before the deadline; it may still be running. Reconcile it by its prompt id."
                    + trace.Describe(),
                ComfyUiErrorCategory.Timeout,
                isOutcomeUnknown: handle is not null,
                innerException: exception,
                handle: handle)
            {
                JobsAhead = trace.JobsAhead
            };
            throw failure;
        }
        finally
        {
            if (referenceId is not null)
            {
                try
                {
                    await DeleteReferencesAsync(referenceId, plan.Uploads.Count, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // The generation outcome stands: a failed cleanup never discards an image that was paid for, and
                    // never hides the generation error. The ComfyUI extension's TTL cleanup reaps any orphaned upload.
                }
            }

            if (events is not null)
            {
                await events.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private async Task<ImageGenerationResult> GenerateOneByOneAsync(ImageGenerationRequest request, CancellationToken cancellationToken)
    {
        var images = new List<GeneratedImage>(request.Count);
        var warnings = new List<string>();
        string? modelId = null;
        TimeSpan? duration = null;
        for (var index = 0; index < request.Count; index++)
        {
            long? seed = request.Seed is { } start ? (start + index) % (ComfyUiWorkflowTemplate.MaxSeed + 1) : null;
            var single = await GenerateAsync(request with { Count = 1, Seed = seed }, cancellationToken).ConfigureAwait(false);
            images.AddRange(single.Images);
            modelId ??= single.ModelId;
            if (single.ComputeDuration is { } ran)
            {
                duration = (duration ?? TimeSpan.Zero) + ran;
            }
            foreach (var warning in single.Warnings.Where(w => !warnings.Contains(w, StringComparer.Ordinal)))
            {
                warnings.Add(warning);
            }
        }

        warnings.Add($"The ComfyUI workflow has no {{{{count}}}} placeholder, so the {request.Count} images were generated one at a time.");
        return new ImageGenerationResult(images, ComfyUiOptions.ProviderName, modelId) { Warnings = warnings, ComputeDuration = duration };
    }

    /// <summary>
    /// Edits one image with the img2img workflow, or with the inpaint workflow when the request has a mask (the base64 text of a
    /// PNG whose transparent pixels are the ones to change).
    /// </summary>
    public Task<ImageGenerationResult> EditAsync(ImageEditRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Prompt);
        var references = new List<ReferenceAsset> { new("inline:comfyui-image-edit", request.ContentType, Content: request.Image) };
        if (!string.IsNullOrWhiteSpace(request.Mask))
        {
            byte[] mask;
            try
            {
                mask = Convert.FromBase64String(request.Mask);
            }
            catch (FormatException exception)
            {
                throw new ArgumentException("The image edit mask must be the base64 text of a PNG.", nameof(request), exception);
            }

            references.Add(new ReferenceAsset("inline:comfyui-image-mask", "image/png", Role: MaskRole, Content: mask));
        }

        return GenerateAsync(
            new ImageGenerationRequest(
                request.Prompt,
                references,
                Count: request.Count,
                Quality: request.Quality,
                OutputFormat: request.OutputFormat),
            cancellationToken);
    }

    // What the last look at the server queue said, so a deadline failure can tell how far from the front the job was.
    private sealed class QueueTrace
    {
        public int? JobsAhead { get; set; }

        public string Describe()
            => JobsAhead is { } ahead and > 0 ? $" It was waiting in the server queue behind {ahead} other job(s)." : string.Empty;
    }

    private async Task<ImageGenerationResult> WaitForResultAsync(
        GenerationJobHandle handle, int count, string? modelId, Func<TimeSpan> remaining, QueueTrace trace, ComfyUiEventListener? events,
        CancellationToken cancellationToken)
    {
        var goneObservations = 0;
        try
        {
            while (true)
            {
                ComfyUiHistory history;
                ComfyUiQueue? queue = null;
                try
                {
                    history = await _api.GetHistoryAsync(handle.ProviderRequestId, cancellationToken).ConfigureAwait(false);
                    if (history.State == GenerationJobState.InProgress)
                    {
                        queue = await _api.GetQueueAsync(cancellationToken).ConfigureAwait(false);
                    }
                }
                catch (ComfyUiException exception) when (IsPollBlip(exception))
                {
                    // A silent or briefly unavailable server does not end the job: keep asking until the deadline.
                    history = new ComfyUiHistory(GenerationJobState.InProgress, []);
                }

                switch (history.State)
                {
                    case GenerationJobState.Completed:
                        return await DownloadAsync(handle, history, count, modelId, cancellationToken).ConfigureAwait(false);
                    case GenerationJobState.Failed:
                        throw ExecutionFailed(history);
                }

                // An empty history is normal while the job waits or runs. If the queue no longer lists the job either,
                // the server lost it (a restart, a cleared queue); two observations in a row rule out the moment between
                // the end of the run and the history write. A poll that failed observes nothing.
                if (queue is null)
                {
                    // Nothing was observed in this round.
                }
                else if (queue.Running.Contains(handle.ProviderRequestId, StringComparer.Ordinal)
                    || queue.Pending.Contains(handle.ProviderRequestId, StringComparer.Ordinal))
                {
                    goneObservations = 0;
                    var pendingIndex = queue.Pending.ToList().FindIndex(id => string.Equals(id, handle.ProviderRequestId, StringComparison.Ordinal));
                    trace.JobsAhead = pendingIndex < 0 ? 0 : queue.Running.Count + pendingIndex;
                }
                else if (++goneObservations >= 2)
                {
                    throw new ComfyUiException(
                        "The ComfyUI job is neither in the queue nor in the history; it was lost.",
                        ComfyUiErrorCategory.JobLost);
                }

                var left = remaining();
                if (left <= TimeSpan.Zero)
                {
                    throw new ComfyUiException(
                        "The ComfyUI job did not finish before the deadline; it may still be running. Reconcile it by its prompt id."
                            + trace.Describe(),
                        ComfyUiErrorCategory.Timeout,
                        isOutcomeUnknown: true)
                    {
                        JobsAhead = trace.JobsAhead
                    };
                }

                await PauseAsync(left, events, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (ComfyUiException exception) when (exception.Handle is null)
        {
            exception.Handle = handle;
            throw;
        }
    }

    private static readonly TimeSpan EventPollInterval = TimeSpan.FromSeconds(10);

    // With an open event socket the poll is only a safety net, so it is slower and ends as soon as the job does.
    private async Task PauseAsync(TimeSpan left, ComfyUiEventListener? events, CancellationToken cancellationToken)
    {
        if (events?.TryTakeSignal() == true)
        {
            return;
        }

        if (events is null || events.Signal.IsCompleted)
        {
            await _delay(left < _pollInterval ? left : _pollInterval, cancellationToken).ConfigureAwait(false);
            return;
        }

        var safety = _pollInterval > EventPollInterval ? _pollInterval : EventPollInterval;
        using var wake = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var pause = _delay(left < safety ? left : safety, wake.Token);
        if (await Task.WhenAny(pause, events.Signal).ConfigureAwait(false) == pause)
        {
            await pause.ConfigureAwait(false);
        }
        else
        {
            events.TryTakeSignal();
            await wake.CancelAsync().ConfigureAwait(false);
        }
    }

    private Uri EventsUri()
    {
        var builder = new UriBuilder(_sender.Url("ws", $"clientId={_clientId}"));
        builder.Scheme = builder.Scheme == Uri.UriSchemeHttps ? "wss" : "ws";
        return builder.Uri;
    }

    // The first reference is named after the job; the others get an id derived from it, so a restart can find and delete them.
    private static string UploadId(string promptId, int index)
        => index == 0
            ? promptId
            : new Guid(SHA256.HashData(Encoding.UTF8.GetBytes($"{promptId}|{index}")).AsSpan(0, 16)).ToString("D");

    private async Task<IReadOnlyList<string>> UploadAsync(PlannedRequest plan, string promptId, CancellationToken cancellationToken)
    {
        var names = new List<string>(plan.Uploads.Count);
        for (var index = 0; index < plan.Uploads.Count; index++)
        {
            var (asset, extension) = plan.Uploads[index];
            names.Add(await _api.UploadReferenceAsync(UploadId(promptId, index), asset, extension, cancellationToken).ConfigureAwait(false));
        }

        return names;
    }

    private async Task DeleteReferencesAsync(string promptId, int count, CancellationToken cancellationToken)
    {
        for (var index = 0; index < count; index++)
        {
            await _api.DeleteReferenceAsync(UploadId(promptId, index), cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task EnsurePersonaLoraAsync(PlannedRequest plan, CancellationToken cancellationToken)
    {
        if (plan.Template.PersonaLoader(plan.ModelAdapters) is not { } loader)
        {
            return;
        }

        var listed = await _api.GetLoraNamesAsync(loader.ClassType, cancellationToken).ConfigureAwait(false);
        if (listed is not null && !listed.Contains(loader.FileName, StringComparer.Ordinal))
        {
            throw new ComfyUiException(
                "The persona LoRA file is not on the ComfyUI server; the job was not queued.", ComfyUiErrorCategory.InvalidWorkflow);
        }
    }

    private static bool JobIsOver(Exception exception)
        => exception is ComfyUiException
        {
            Category: ComfyUiErrorCategory.ExecutionFailed or ComfyUiErrorCategory.JobLost or ComfyUiErrorCategory.InvalidOutput
                or ComfyUiErrorCategory.OutOfMemory or ComfyUiErrorCategory.ReferenceCleanupFailed
        };

    private static bool IsPollBlip(ComfyUiException exception)
        => exception.Category is ComfyUiErrorCategory.Unavailable or ComfyUiErrorCategory.Timeout or ComfyUiErrorCategory.Unknown;

    private async Task BestEffortCancelAsync(GenerationJobHandle handle)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            await CancelAsync(handle, limit.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException or ArgumentException)
        {
            // Best effort: the original failure is what the caller needs to see.
        }
    }

    /// <summary>
    /// Submits the job and returns its handle. With an <paramref name="idempotencyKey"/> the prompt id is derived from
    /// the key, and a job that the server already knows (in the history or the queue) is not submitted again.
    /// </summary>
    public async Task<GenerationJobHandle> SubmitAsync(
        ImageGenerationRequest request, string? idempotencyKey = null, CancellationToken cancellationToken = default)
    {
        var plan = Plan(request);
        var promptId = idempotencyKey is null ? NewPromptId() : DerivePromptId(idempotencyKey);
        var started = _time.GetTimestamp();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_queueWait);
        var token = deadline.Token;
        string? referenceId = null;
        var accepted = false;
        Exception? primaryFailure = null;
        try
        {
            // Same-key submits are serialized: the second one finds the job the first one queued instead of posting again.
            using var promptLock = idempotencyKey is null
                ? null
                : await _gate.LockPromptAsync(promptId, token).ConfigureAwait(false);
            using var slot = await _gate.AcquireAsync(
                _hostKey, _hostLimit, _scope, _scopeLimit, _timeout - _time.GetElapsedTime(started), token).ConfigureAwait(false);
            deadline.CancelAfter(_timeout);
            if (idempotencyKey is not null && await IsKnownAsync(promptId, token).ConfigureAwait(false))
            {
                return CreateHandle(promptId, plan.Count, plan.Uploads.Count, modelId: plan.Template.ResolveModelId(plan.Values.Checkpoint));
            }

            await EnsureQueueCapacityAsync(token).ConfigureAwait(false);
            await EnsurePersonaLoraAsync(plan, token).ConfigureAwait(false);
            if (plan.Uploads.Count > 0)
            {
                referenceId = promptId;
            }

            var names = await UploadAsync(plan, promptId, token).ConfigureAwait(false);
            var graph = Render(plan, names, promptId);
            var modelId = plan.Template.ResolveModelId(plan.Values.Checkpoint);
            try
            {
                var handle = await SubmitCoreAsync(graph, plan, promptId, modelId, token).ConfigureAwait(false);
                accepted = true;
                return handle;
            }
            catch (ComfyUiException exception) when (exception.Handle is not null)
            {
                // The submit may have been accepted. Keep its reference so reconciliation can finish the job.
                accepted = true;
                throw;
            }
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            var failure = new ComfyUiException(
                "The ComfyUI submit did not finish before the deadline.",
                ComfyUiErrorCategory.Timeout,
                innerException: exception);
            primaryFailure = failure;
            throw failure;
        }
        catch (Exception exception)
        {
            primaryFailure = exception;
            throw;
        }
        finally
        {
            if (referenceId is not null && !accepted)
            {
                try
                {
                    await DeleteReferencesAsync(referenceId, plan.Uploads.Count, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception) when (primaryFailure is not null)
                {
                    // Preserve the submit failure. The extension's TTL cleanup reaps any orphaned upload.
                }
                catch (Exception exception)
                {
                    throw new ComfyUiException(
                        "ComfyUI could not confirm cleanup of a reference upload after a rejected submit.",
                        ComfyUiErrorCategory.ReferenceCleanupFailed,
                        innerException: exception);
                }
            }
        }
    }

    /// <inheritdoc />
    public async Task<GenerationJobStatus> GetStatusAsync(GenerationJobHandle handle, CancellationToken cancellationToken = default)
    {
        var id = ValidateHandle(handle);
        var history = await _api.GetHistoryAsync(id, cancellationToken).ConfigureAwait(false);
        if (history.State != GenerationJobState.InProgress)
        {
            await DeleteReferencesAsync(id, UploadCount(handle), cancellationToken).ConfigureAwait(false);
        }

        return new GenerationJobStatus(history.State, history.FailureCode, history.FailureMessage);
    }

    /// <inheritdoc />
    public async Task<ImageGenerationResult> GetResultAsync(GenerationJobHandle handle, CancellationToken cancellationToken = default)
    {
        var id = ValidateHandle(handle);
        var history = await _api.GetHistoryAsync(id, cancellationToken).ConfigureAwait(false);
        if (history.State == GenerationJobState.InProgress)
        {
            throw new InvalidOperationException("The ComfyUI job is not completed (state: InProgress).");
        }

        try
        {
            if (history.State != GenerationJobState.Completed)
            {
                throw ExecutionFailed(history);
            }

            var count = handle.ProviderData is not null
                && handle.ProviderData.TryGetValue(CountKey, out var text)
                && int.TryParse(text, out var parsed)
                    ? Math.Clamp(parsed, 1, _policy.MaxImageCount)
                    : 1;
            var modelId = handle.ProviderData is not null && handle.ProviderData.TryGetValue(ModelIdKey, out var modelText)
                ? modelText
                : null;
            return await DownloadAsync(handle, history, count, modelId, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await DeleteReferencesAsync(id, UploadCount(handle), CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Cancels a job without touching work that is not ours. A pending job is removed from the queue by its id. A
    /// running job is interrupted only when the host allows it (<see cref="ComfyUiHostPolicy.AllowInterrupt"/>) and
    /// <c>GET /queue</c> shows this job as running right now; a job the server does not list is never interrupted,
    /// because the running job could belong to someone else. The per-job interrupt behaviour is unverified until the
    /// live check.
    /// </summary>
    public async Task<ComfyUiCancelOutcome> CancelAsync(GenerationJobHandle handle, CancellationToken cancellationToken = default)
    {
        var id = ValidateHandle(handle);
        var queue = await _api.GetQueueAsync(cancellationToken).ConfigureAwait(false);
        if (queue.Pending.Contains(id, StringComparer.Ordinal))
        {
            await _api.DeleteQueuedAsync(id, cancellationToken).ConfigureAwait(false);
            await DeleteReferencesAsync(id, UploadCount(handle), cancellationToken).ConfigureAwait(false);
            return ComfyUiCancelOutcome.RemovedFromQueue;
        }

        if (queue.Running.Contains(id, StringComparer.Ordinal))
        {
            // POST /interrupt stops whatever runs on the server, so it is sent only while this job is the only running
            // item, and the queue is read again right before. A job that starts between that read and the interrupt is
            // the residual race this cannot close.
            if (!_policy.AllowInterrupt || !IsSoleRunning(queue, id))
            {
                return ComfyUiCancelOutcome.RunningNotInterrupted;
            }

            var recheck = await _api.GetQueueAsync(cancellationToken).ConfigureAwait(false);
            if (IsSoleRunning(recheck, id))
            {
                await _api.InterruptAsync(id, cancellationToken).ConfigureAwait(false);
                await DeleteReferencesAsync(id, UploadCount(handle), cancellationToken).ConfigureAwait(false);
                return ComfyUiCancelOutcome.Interrupted;
            }

            if (recheck.Running.Contains(id, StringComparer.Ordinal))
            {
                return ComfyUiCancelOutcome.RunningNotInterrupted;
            }
        }

        var history = await _api.GetHistoryAsync(id, cancellationToken).ConfigureAwait(false);
        await DeleteReferencesAsync(id, UploadCount(handle), cancellationToken).ConfigureAwait(false);
        return history.State == GenerationJobState.InProgress ? ComfyUiCancelOutcome.NotFound : ComfyUiCancelOutcome.AlreadyFinished;
    }

    private static bool IsSoleRunning(ComfyUiQueue queue, string id)
        => queue.RunningCount == 1 && queue.Running.Count == 1 && string.Equals(queue.Running[0], id, StringComparison.Ordinal);

    private const string CountKey = "count";
    private const string ClientIdKey = "client_id";
    private const string HasReferenceKey = "has_reference";
    private const string ReferenceCountKey = "reference_count";
    private const string ScopeFingerprintKey = "scope_fingerprint";
    private const string SeedKey = "seed";
    private const string ModelIdKey = "model_id";
    private const string ParametersKey = "parameters";

    // The profile the quality of the request names and the workflow its references and mask need.
    private (ComfyUiProfile Profile, ComfyUiWorkflowTemplate Template, string TemplateId) SelectTemplate(ImageGenerationRequest request)
    {
        var profile = _default;
        var quality = request.Quality?.Trim();
        if (!string.IsNullOrEmpty(quality) && _profiles.Count > 0 && !_profiles.TryGetValue(quality, out profile!))
        {
            throw new ArgumentException(
                $"ComfyUI has no profile for that quality. Configured profiles: {string.Join(", ", _profiles.Keys)}.", nameof(request));
        }

        var all = request.References ?? [];
        var masks = all.Count(IsMask);
        var count = all.Count - masks;
        if (masks > 0)
        {
            if (masks > 1 || count != 1)
            {
                throw new ArgumentException("A ComfyUI masked edit takes one image and one mask.", nameof(request));
            }

            var inpaint = _inpaintTemplate
                ?? throw new ArgumentException("A ComfyUI mask requires an InpaintWorkflowTemplate configured by the operator.", nameof(request));
            return (profile, inpaint, ComfyUiGenerationParameters.FingerprintOf(_options.InpaintWorkflowTemplate));
        }

        if (count == 0)
        {
            return (profile, profile.Template, profile.TemplateId);
        }

        if (count == 1)
        {
            var single = profile.ImageToImage
                ?? throw new ArgumentException("ComfyUI img2img requires an ImageToImageWorkflowTemplate configured by the operator.", nameof(request));
            return (profile, single, profile.ImageToImageId!);
        }

        if (_multiReferenceTemplate is null)
        {
            throw new ArgumentException(
                "ComfyUI accepts one reference image per request without a MultiReferenceWorkflowTemplate configured by the operator.",
                nameof(request));
        }

        if (_multiReferenceTemplate.ReferenceCount != count)
        {
            throw new ArgumentException(
                $"The ComfyUI multi-reference workflow takes exactly {_multiReferenceTemplate.ReferenceCount} reference images.",
                nameof(request));
        }

        return (profile, _multiReferenceTemplate, ComfyUiGenerationParameters.FingerprintOf(_options.MultiReferenceWorkflowTemplate));
    }

    private static bool IsMask(ReferenceAsset reference) => string.Equals(reference.Role, MaskRole, StringComparison.OrdinalIgnoreCase);

    private PlannedRequest Plan(ImageGenerationRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Prompt);

        if (!string.IsNullOrWhiteSpace(request.OutputFormat) && !request.OutputFormat.Trim().Equals("png", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("ComfyUI outputs PNG images; other output formats are not supported.", nameof(request));
        }

        var (profile, template, templateId) = SelectTemplate(request);
        var all = request.References ?? [];
        var hasMask = all.Any(IsMask);
        // The mask is uploaded last.
        var uploads = all.OrderBy(IsMask)
            .Select(reference => (Asset: reference, Extension: ComfyUiReferenceImage.Validate(reference, _policy)))
            .ToArray();
        if (hasMask && uploads[^1].Extension != ".png")
        {
            throw new ArgumentException("The ComfyUI mask must be a PNG.", nameof(request));
        }

        if (request.Seed is < 0 or > ComfyUiWorkflowTemplate.MaxSeed)
        {
            throw new ArgumentException($"The seed must be between 0 and {ComfyUiWorkflowTemplate.MaxSeed}.", nameof(request));
        }

        var count = request.Count < 1 ? 1 : request.Count;
        if (count > _policy.MaxImageCount || (count > 1 && !template.Uses("count")))
        {
            throw new ArgumentException(
                $"The image count must be between 1 and {(template.Uses("count") ? _policy.MaxImageCount : 1)} for this workflow.",
                nameof(request));
        }

        var hasSize = template.Uses("width") && template.Uses("height");
        if (!string.IsNullOrWhiteSpace(request.AspectRatio) && !hasSize)
        {
            throw new ArgumentException("The workflow template has no size placeholders, so an aspect ratio cannot be applied.", nameof(request));
        }

        ValidateParameters(request, template);
        var checkpoint = profile.Checkpoint;
        if (!string.IsNullOrWhiteSpace(request.ModelId))
        {
            var model = request.ModelId.Trim();
            if (template.Uses("checkpoint"))
            {
                checkpoint = _policy.AllowedCheckpoints.Contains(model, StringComparer.Ordinal)
                    ? model
                    : throw new ArgumentException("The requested model is not on the ComfyUI host checkpoint allowlist.", nameof(request));
            }
            else if (!string.Equals(template.ResolveModelId(checkpoint), model, StringComparison.Ordinal))
            {
                throw new ArgumentException("The ComfyUI workflow fixes its model, so another model cannot be requested.", nameof(request));
            }
        }

        var sizes = new ComfyUiOptions { Width = profile.Width, Height = profile.Height, AspectRatioSizes = profile.AspectRatioSizes };
        var ((width, height), sizeNote) = ComfyUiAspectRatios.ResolveWithNote(request.AspectRatio, sizes);
        // The negative prompt of the request wins; the configured one is the default.
        var negative = EscapeWeights(string.IsNullOrWhiteSpace(request.NegativePrompt) ? _options.NegativePrompt : request.NegativePrompt.Trim());
        var values = new ComfyUiRenderValues(
            EscapeWeights(request.Prompt),
            negative,
            request.Seed ?? _seedSource(),
            width,
            height,
            checkpoint,
            count,
            request.Steps ?? profile.Steps,
            request.Cfg ?? profile.Cfg,
            request.Sampler ?? profile.Sampler,
            Denoise: profile.Denoise);
        values = values with { OutputPrefix = OutputPrefixFor("validation") };
        var validationNames = uploads.Select((upload, index) => $"lari_ref_validation{index}{upload.Extension}").ToArray();
        _ = template.Render(WithReferences(values, validationNames, hasMask), _policy, request.ModelAdapters);
        var warnings = new List<string>();
        if (sizeNote is not null)
        {
            warnings.Add(sizeNote);
        }

        if (!string.IsNullOrWhiteSpace(request.Quality) && _profiles.Count == 0)
        {
            warnings.Add("The requested quality was ignored: no ComfyUI profiles are configured.");
        }

        return new PlannedRequest(template, values, count, uploads, hasMask, request.ModelAdapters, warnings, templateId);
    }

    // Values of the request are held to the host ceilings and must have a place in the workflow: nothing is dropped silently.
    private void ValidateParameters(ImageGenerationRequest request, ComfyUiWorkflowTemplate template)
    {
        var maxSteps = Math.Min(ComfyUiHostPolicy.MaxStepsCeiling, _policy.MaxTotalSteps);
        if (request.Steps is { } steps && (!template.Uses("steps") || steps < 1 || steps > maxSteps))
        {
            throw new ArgumentException($"Steps must be between 1 and {maxSteps}, on a workflow with a {{{{steps}}}} placeholder.", nameof(request));
        }

        if (request.Cfg is { } cfg && (!template.Uses("cfg") || !double.IsFinite(cfg) || cfg < 0 || cfg > ComfyUiHostPolicy.MaxCfgCeiling))
        {
            throw new ArgumentException(
                $"Cfg must be between 0 and {ComfyUiHostPolicy.MaxCfgCeiling}, on a workflow with a {{{{cfg}}}} placeholder.", nameof(request));
        }

        if (request.Sampler is { } sampler && (!template.Uses("sampler") || !Regex.IsMatch(sampler, @"\A[A-Za-z0-9_+.\-]{1,40}\z")))
        {
            throw new ArgumentException("The sampler name is not valid, or the workflow has no {{sampler}} placeholder.", nameof(request));
        }
    }

    private static ComfyUiRenderValues WithReferences(ComfyUiRenderValues values, IReadOnlyList<string> names, bool hasMask)
    {
        if (names.Count == 0)
        {
            return values;
        }

        var references = names.Take(names.Count - (hasMask ? 1 : 0)).ToArray();
        return values with
        {
            ReferenceImage = references[0],
            ReferenceImages = references[1..],
            MaskImage = hasMask ? names[^1] : null
        };
    }

    private string EscapeWeights(string text)
        => _options.EscapePromptWeights && !string.IsNullOrEmpty(text) ? text.Replace("(", "\\(", StringComparison.Ordinal).Replace(")", "\\)", StringComparison.Ordinal) : text;

    private string Render(PlannedRequest plan, IReadOnlyList<string> names, string promptId)
        => plan.Template.Render(
            WithReferences(plan.Values, names, plan.HasMask) with { OutputPrefix = OutputPrefixFor(promptId) }, _policy, plan.ModelAdapters);

    // One folder per scope (tenant) and the job id in the file name: the outputs of a job are easy to find and to delete.
    private string OutputPrefixFor(string promptId) => $"lari/{ScopeFolder}/{promptId}";

    private string ScopeFolder => _scopeFingerprint[..16];

    private bool DeletesOutputs
        => _options.DeleteOutputsAfterDownload
            && _profiles.Values.Append(_default)
                .SelectMany(profile => new[] { profile.Template, profile.ImageToImage })
                .Append(_multiReferenceTemplate)
                .Append(_inpaintTemplate)
                .Any(template => template?.Uses("output_prefix") == true);

    /// <inheritdoc />
    public async Task<GenerationQueueHealth> GetQueueHealthAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var queue = await _api.GetQueueAsync(cancellationToken).ConfigureAwait(false);
            return new GenerationQueueHealth(true, queue.RunningCount, queue.PendingCount, _maxQueueDepth);
        }
        catch (ComfyUiException exception)
        {
            return new GenerationQueueHealth(false, 0, 0, _maxQueueDepth, exception.Category.ToString());
        }
    }

    private async Task EnsureQueueCapacityAsync(CancellationToken cancellationToken)
    {
        var queue = await _api.GetQueueAsync(cancellationToken).ConfigureAwait(false);
        if (queue.Depth >= _maxQueueDepth)
        {
            throw new ComfyUiException(
                $"The ComfyUI queue has {queue.Depth} jobs (limit {_maxQueueDepth}); the job was not queued.",
                ComfyUiErrorCategory.QueueFull);
        }
    }

    private async Task<GenerationJobHandle> SubmitCoreAsync(
        string graph, PlannedRequest plan, string promptId, string? modelId, CancellationToken cancellationToken)
    {
        var uploads = plan.Uploads.Count;
        // How the image is made is read from the graph that is sent and kept in the handle, so a job reconciled after a restart reports it too.
        var parameters = ComfyUiGenerationParameters.Describe(graph, plan.Values.Negative, plan.Template.Uses("negative"), plan.TemplateId);
        try
        {
            var accepted = await _api.SubmitAsync(graph, _clientId, promptId, cancellationToken).ConfigureAwait(false);
            return CreateHandle(accepted, plan.Count, uploads, plan.Values.Seed, modelId, parameters);
        }
        catch (ComfyUiException exception) when (exception.IsOutcomeUnknown)
        {
            // The job may have been accepted: hand back the id so the caller reconciles instead of submitting again.
            exception.Handle = CreateHandle(promptId, plan.Count, uploads, plan.Values.Seed, modelId, parameters);
            throw;
        }
    }

    private async Task<bool> IsKnownAsync(string promptId, CancellationToken cancellationToken)
    {
        var history = await _api.GetHistoryAsync(promptId, cancellationToken).ConfigureAwait(false);
        if (history.State != GenerationJobState.InProgress)
        {
            return true;
        }

        var queue = await _api.GetQueueAsync(cancellationToken).ConfigureAwait(false);
        return queue.Running.Contains(promptId, StringComparer.Ordinal) || queue.Pending.Contains(promptId, StringComparer.Ordinal);
    }

    private async Task<ImageGenerationResult> DownloadAsync(
        GenerationJobHandle handle, ComfyUiHistory history, int count, string? modelId, CancellationToken cancellationToken)
    {
        if (history.Files.Count < count)
        {
            throw new ComfyUiException(
                $"ComfyUI returned {history.Files.Count} of the {count} requested images.",
                ComfyUiErrorCategory.InvalidOutput,
                handle: handle);
        }

        long? seed = handle.ProviderData is not null
            && handle.ProviderData.TryGetValue(SeedKey, out var seedText)
            && long.TryParse(seedText, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var parsedSeed)
                ? parsedSeed
                : null;
        var parameters = ReadParameters(handle);
        var images = new List<GeneratedImage>();
        foreach (var file in history.Files.Take(count))
        {
            try
            {
                var downloaded = await _downloader.DownloadAsync(file, cancellationToken).ConfigureAwait(false);
                var content = _options.StripImageMetadata && downloaded.ContentType == "image/png"
                    ? ComfyUiPngMetadata.StripTextChunks(downloaded.Content)
                    : downloaded.Content;
                images.Add(new GeneratedImage(content, downloaded.ContentType, ProviderRequestId: handle.ProviderRequestId) { Seed = seed, Parameters = parameters }.WithDimensionsFromContent());
            }
            catch (ComfyUiException exception)
            {
                exception.Handle ??= handle;
                throw;
            }
        }

        var warnings = new List<string>();
        if (parameters is { NegativePrompt: not null, NegativePromptApplied: false })
        {
            // A negative prompt that was asked for and cannot act is reported, never dropped without a word.
            warnings.Add(parameters.Cfg is <= 1.0
                ? "The negative prompt was ignored: the workflow runs without guidance (cfg 1 or lower), as a distilled model does, so it has no negative branch."
                : "The negative prompt was ignored: the workflow template has no {{negative}} placeholder.");
        }

        if (DeletesOutputs)
        {
            try
            {
                await _api.DeleteOutputsAsync(handle.ProviderRequestId, ScopeFolder, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
            {
                warnings.Add("The generated files could not be deleted from the ComfyUI server; they stay in its output folder.");
            }
        }

        return new ImageGenerationResult(
            images, ComfyUiOptions.ProviderName, modelId)
        {
            Warnings = warnings,
            ComputeDuration = history.Duration
        };
    }

    private GenerationJobHandle CreateHandle(
        string promptId, int count, int uploads = 0, long? seed = null, string? modelId = null, ImageGenerationParameters? parameters = null)
    {
        var providerData = new Dictionary<string, string>
        {
            [ClientIdKey] = _clientId,
            [CountKey] = count.ToString(System.Globalization.CultureInfo.InvariantCulture),
            [ScopeFingerprintKey] = _scopeFingerprint
        };
        if (uploads > 0)
        {
            providerData[HasReferenceKey] = "true";
        }

        if (uploads > 1)
        {
            providerData[ReferenceCountKey] = uploads.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        if (seed is { } used)
        {
            providerData[SeedKey] = used.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        if (!string.IsNullOrWhiteSpace(modelId))
        {
            providerData[ModelIdKey] = modelId;
        }

        if (parameters is not null)
        {
            providerData[ParametersKey] = System.Text.Json.JsonSerializer.Serialize(parameters);
        }

        return new GenerationJobHandle(
            promptId,
            ComfyUiOptions.ProviderName,
            modelId,
            providerData);
    }

    private static ImageGenerationParameters? ReadParameters(GenerationJobHandle handle)
    {
        if (handle.ProviderData is null || !handle.ProviderData.TryGetValue(ParametersKey, out var json))
        {
            return null;
        }

        try
        {
            return System.Text.Json.JsonSerializer.Deserialize<ImageGenerationParameters>(json);
        }
        catch (System.Text.Json.JsonException)
        {
            // A handle written by hand or by another version: the image is still returned, without its parameters.
            return null;
        }
    }

    private static int UploadCount(GenerationJobHandle handle)
    {
        if (handle.ProviderData is null
            || !handle.ProviderData.TryGetValue(HasReferenceKey, out var value)
            || !string.Equals(value, "true", StringComparison.Ordinal))
        {
            return 0;
        }

        return handle.ProviderData.TryGetValue(ReferenceCountKey, out var text) && int.TryParse(text, out var count)
            ? Math.Clamp(count, 1, ComfyUiWorkflowTemplate.MaxReferenceImages + 1)
            : 1;
    }

    /// <summary>The scope fingerprint stored in each durable handle; another scope refuses that handle.</summary>
    internal string ScopeFingerprint => _scopeFingerprint;

    private string ValidateHandle(GenerationJobHandle handle)
    {
        ArgumentNullException.ThrowIfNull(handle);
        if (!string.Equals(handle.ProviderName, ComfyUiOptions.ProviderName, StringComparison.Ordinal)
            || !ComfyUiApi.IsValidPromptId(handle.ProviderRequestId)
            || !Guid.TryParseExact(handle.ProviderRequestId, "D", out _)
            || handle.ProviderData is null
            || !handle.ProviderData.TryGetValue(ScopeFingerprintKey, out var handleScope)
            || !string.Equals(handleScope, _scopeFingerprint, StringComparison.Ordinal))
        {
            throw new ArgumentException("The handle does not belong to a ComfyUI job of this scope.", nameof(handle));
        }

        return handle.ProviderRequestId;
    }

    private static string NewPromptId() => Guid.NewGuid().ToString("D");

    private string DerivePromptId(string idempotencyKey)
    {
        // The same key for the same server and scope always gives the same UUID, so a resubmit after a crash finds the
        // job. The server requires a UUID; the durable handle separately carries the scope fingerprint.
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{_hostKey}|{_scope}|{idempotencyKey}"));
        return new Guid(hash.AsSpan(0, 16)).ToString("D");
    }

    private static string CalculateScopeFingerprint(string hostKey, string scope)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"scope|{hostKey}|{scope}")), 0, 16).ToLowerInvariant();

    // A job that ran out of GPU memory can succeed later (a smaller size, a quieter GPU), so it is transient (unverified).
    private static ComfyUiException ExecutionFailed(ComfyUiHistory history)
        => new(
            $"ComfyUI failed the job ({history.FailureCode}): {history.FailureMessage}",
            history.FailureMessage?.Contains("out of memory", StringComparison.OrdinalIgnoreCase) == true
                ? ComfyUiErrorCategory.OutOfMemory
                : ComfyUiErrorCategory.ExecutionFailed);
}
