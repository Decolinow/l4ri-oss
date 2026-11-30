using System.Security.Cryptography;
using System.Text;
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
/// values, submits it once with its own <c>prompt_id</c>, polls <c>/history/{prompt_id}</c> until the deadline and
/// downloads the output through <c>/view</c>, always from the configured BaseUrl.
/// <para>
/// The restart-safe calls (<see cref="IAsyncGenerationClient{TRequest, TResult}"/>) let the caller keep the
/// <see cref="GenerationJobHandle"/> (the <c>prompt_id</c>) right after the submit is accepted: after a crash the job is
/// looked up in the history by that id and never generated again. A timeout surfaces as a
/// <see cref="ComfyUiException"/> with <see cref="ComfyUiException.Handle"/> set, to be reconciled the same way.
/// </para>
/// </summary>
public sealed class ComfyUiImageGenerationClient : IImageGenerationClient, IImageEditingClient, IAsyncGenerationClient<ImageGenerationRequest, ImageGenerationResult>
{
    private readonly ComfyUiOptions _options;
    private readonly ComfyUiHostPolicy _policy;
    private readonly ComfyUiWorkflowTemplate _template;
    private readonly ComfyUiWorkflowTemplate? _imageToImageTemplate;
    private readonly ComfyUiRequestSender _sender;
    private readonly ComfyUiApi _api;
    private readonly ComfyUiConcurrencyGate _gate;
    private readonly TimeProvider _time;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly Func<long> _seedSource;
    private readonly string _hostKey;
    private readonly string _clientId = $"lari-{Guid.NewGuid():N}";
    private readonly TimeSpan _timeout;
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
        ReferenceAsset? Reference,
        string? ReferenceExtension,
        IReadOnlyList<ImageModelAdapter>? ModelAdapters);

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
        Func<long>? seedSource)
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

        var baseUrl = ComfyUiBaseUrl.Parse(options.BaseUrl);
        _hostKey = ComfyUiBaseUrl.HostKey(baseUrl);
        _template = ComfyUiWorkflowTemplate.Parse(options.WorkflowTemplate, policy);
        if (_template.Uses("reference_image_1"))
        {
            throw new ComfyUiException(
                "Configure img2img in ImageToImageWorkflowTemplate; WorkflowTemplate is for text-to-image requests.",
                ComfyUiErrorCategory.InvalidWorkflow);
        }

        if (!string.IsNullOrWhiteSpace(options.ImageToImageWorkflowTemplate))
        {
            _imageToImageTemplate = ComfyUiWorkflowTemplate.Parse(options.ImageToImageWorkflowTemplate, policy);
            if (!_imageToImageTemplate.Uses("reference_image_1"))
            {
                throw new ComfyUiException(
                    "ImageToImageWorkflowTemplate must use {{reference_image_1}} and {{denoise}}.",
                    ComfyUiErrorCategory.InvalidWorkflow);
            }
        }

        _timeout = TimeSpan.FromSeconds(Math.Clamp(options.TimeoutSeconds, 1, Math.Max(1, policy.MaxTimeoutSeconds)));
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
        var plan = Plan(request);
        var started = _time.GetTimestamp();
        TimeSpan Remaining() => _timeout - _time.GetElapsedTime(started);

        // One deadline covers the whole call: the wait for a slot, the queue check, the submit, every history poll and
        // every download. Each HTTP call also has its own, shorter timeout.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_timeout);
        var token = deadline.Token;
        GenerationJobHandle? handle = null;
        string? referenceId = null;
        Exception? primaryFailure = null;
        try
        {
            using var slot = await _gate.AcquireAsync(_hostKey, _hostLimit, _scope, _scopeLimit, Remaining(), token).ConfigureAwait(false);
            try
            {
                await EnsureQueueCapacityAsync(token).ConfigureAwait(false);
                var promptId = NewPromptId();
                if (plan.Reference is not null)
                {
                    referenceId = promptId;
                }

                var referenceName = plan.Reference is null
                    ? null
                    : await _api.UploadReferenceAsync(promptId, plan.Reference, plan.ReferenceExtension!, token).ConfigureAwait(false);
                var graph = Render(plan, referenceName);
                try
                {
                    handle = await SubmitCoreAsync(graph, plan.Count, promptId, plan.Reference is not null, token).ConfigureAwait(false);
                }
                catch (ComfyUiException exception) when (exception.Handle is not null)
                {
                    handle = exception.Handle;
                    throw;
                }

                return await WaitForResultAsync(handle, plan.Count, Remaining, token).ConfigureAwait(false);
            }
            catch (Exception exception) when (handle is not null && (exception is OperationCanceledException
                || exception is ComfyUiException { Category: ComfyUiErrorCategory.Timeout }))
            {
                // Stop the remote work before the slot is released, so a timed-out job does not keep the GPU busy.
                await BestEffortCancelAsync(handle).ConfigureAwait(false);
                throw;
            }
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            var failure = new ComfyUiException(
                "The ComfyUI job did not finish before the deadline; it may still be running. Reconcile it by its prompt id.",
                ComfyUiErrorCategory.Timeout,
                isOutcomeUnknown: handle is not null,
                innerException: exception,
                handle: handle);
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
            if (referenceId is not null)
            {
                try
                {
                    await _api.DeleteReferenceAsync(referenceId, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception) when (primaryFailure is not null)
                {
                    // Preserve the generation error. The ComfyUI extension's TTL cleanup reaps any orphaned upload.
                }
                catch (Exception exception)
                {
                    throw new ComfyUiException(
                        "ComfyUI generated the image but could not confirm cleanup of its reference upload.",
                        ComfyUiErrorCategory.ReferenceCleanupFailed,
                        innerException: exception,
                        handle: handle);
                }
            }
        }
    }

    /// <summary>Runs a one-image img2img edit. Inpainting masks are not supported by this workflow contract.</summary>
    public Task<ImageGenerationResult> EditAsync(ImageEditRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Prompt);
        if (!string.IsNullOrWhiteSpace(request.Mask))
        {
            throw new ArgumentException("ComfyUI img2img does not support masks; use a workflow with explicit mask support.", nameof(request));
        }

        return GenerateAsync(
            new ImageGenerationRequest(
                request.Prompt,
                [new ReferenceAsset("inline:comfyui-image-edit", request.ContentType, Content: request.Image)],
                Count: request.Count,
                Quality: request.Quality,
                OutputFormat: request.OutputFormat),
            cancellationToken);
    }

    private async Task<ImageGenerationResult> WaitForResultAsync(
        GenerationJobHandle handle, int count, Func<TimeSpan> remaining, CancellationToken cancellationToken)
    {
        var goneObservations = 0;
        try
        {
            while (true)
            {
                var history = await _api.GetHistoryAsync(handle.ProviderRequestId, cancellationToken).ConfigureAwait(false);
                switch (history.State)
                {
                    case GenerationJobState.Completed:
                        return await DownloadAsync(handle, history, count, cancellationToken).ConfigureAwait(false);
                    case GenerationJobState.Failed:
                        throw ExecutionFailed(history);
                }

                // An empty history is normal while the job waits or runs. If the queue no longer lists the job either,
                // the server lost it (a restart, a cleared queue); two observations in a row rule out the moment between
                // the end of the run and the history write.
                var queue = await _api.GetQueueAsync(cancellationToken).ConfigureAwait(false);
                if (queue.Running.Contains(handle.ProviderRequestId, StringComparer.Ordinal)
                    || queue.Pending.Contains(handle.ProviderRequestId, StringComparer.Ordinal))
                {
                    goneObservations = 0;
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
                        "The ComfyUI job did not finish before the deadline; it may still be running. Reconcile it by its prompt id.",
                        ComfyUiErrorCategory.Timeout,
                        isOutcomeUnknown: true);
                }

                await _delay(left < _pollInterval ? left : _pollInterval, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (ComfyUiException exception) when (exception.Handle is null)
        {
            exception.Handle = handle;
            throw;
        }
    }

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
        deadline.CancelAfter(_timeout);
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
            if (idempotencyKey is not null && await IsKnownAsync(promptId, token).ConfigureAwait(false))
            {
                return CreateHandle(promptId, plan.Count, plan.Reference is not null);
            }

            await EnsureQueueCapacityAsync(token).ConfigureAwait(false);
            if (plan.Reference is not null)
            {
                referenceId = promptId;
            }

            var referenceName = plan.Reference is null
                ? null
                : await _api.UploadReferenceAsync(promptId, plan.Reference, plan.ReferenceExtension!, token).ConfigureAwait(false);
            var graph = Render(plan, referenceName);
            try
            {
                var handle = await SubmitCoreAsync(graph, plan.Count, promptId, plan.Reference is not null, token).ConfigureAwait(false);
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
                    await _api.DeleteReferenceAsync(referenceId, CancellationToken.None).ConfigureAwait(false);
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
        if (HasReference(handle) && history.State != GenerationJobState.InProgress)
        {
            await _api.DeleteReferenceAsync(id, cancellationToken).ConfigureAwait(false);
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
            return await DownloadAsync(handle, history, count, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (HasReference(handle))
            {
                await _api.DeleteReferenceAsync(id, CancellationToken.None).ConfigureAwait(false);
            }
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
            if (HasReference(handle))
            {
                await _api.DeleteReferenceAsync(id, cancellationToken).ConfigureAwait(false);
            }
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
                if (HasReference(handle))
                {
                    await _api.DeleteReferenceAsync(id, cancellationToken).ConfigureAwait(false);
                }
                return ComfyUiCancelOutcome.Interrupted;
            }

            if (recheck.Running.Contains(id, StringComparer.Ordinal))
            {
                return ComfyUiCancelOutcome.RunningNotInterrupted;
            }
        }

        var history = await _api.GetHistoryAsync(id, cancellationToken).ConfigureAwait(false);
        if (HasReference(handle))
        {
            await _api.DeleteReferenceAsync(id, cancellationToken).ConfigureAwait(false);
        }
        return history.State == GenerationJobState.InProgress ? ComfyUiCancelOutcome.NotFound : ComfyUiCancelOutcome.AlreadyFinished;
    }

    private static bool IsSoleRunning(ComfyUiQueue queue, string id)
        => queue.RunningCount == 1 && queue.Running.Count == 1 && string.Equals(queue.Running[0], id, StringComparison.Ordinal);

    private const string CountKey = "count";
    private const string ClientIdKey = "client_id";
    private const string HasReferenceKey = "has_reference";
    private const string ScopeFingerprintKey = "scope_fingerprint";

    private PlannedRequest Plan(ImageGenerationRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Prompt);

        var references = request.References ?? [];
        if (references.Count > 1)
        {
            throw new ArgumentException("ComfyUI img2img accepts one reference image per request.", nameof(request));
        }

        if (!string.IsNullOrWhiteSpace(request.OutputFormat) && !request.OutputFormat.Trim().Equals("png", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("ComfyUI outputs PNG images; other output formats are not supported.", nameof(request));
        }

        var reference = references.Count == 1 ? references[0] : null;
        var template = _template;
        string? extension = null;
        if (reference is not null)
        {
            template = _imageToImageTemplate
                ?? throw new ArgumentException(
                    "ComfyUI img2img requires an ImageToImageWorkflowTemplate configured by the operator.",
                    nameof(request));
            extension = ComfyUiReferenceImage.Validate(reference, _policy);
        }

        var count = request.Count < 1 ? 1 : request.Count;
        if (reference is not null && count != 1)
        {
            throw new ArgumentException("ComfyUI img2img currently generates one image per reference request.", nameof(request));
        }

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

        var (width, height) = ComfyUiAspectRatios.Resolve(request.AspectRatio, _options);
        var values = new ComfyUiRenderValues(
            request.Prompt,
            _options.NegativePrompt,
            _seedSource(),
            width,
            height,
            _options.Checkpoint,
            count,
            _options.Steps,
            _options.Cfg,
            _options.Sampler,
            Denoise: _options.ImageToImageDenoise);
        var validationValues = reference is null
            ? values
            : values with { ReferenceImage = $"lari_ref_validation{extension}" };
        _ = template.Render(validationValues, _policy, request.ModelAdapters);
        return new PlannedRequest(template, values, count, reference, extension, request.ModelAdapters);
    }

    private string Render(PlannedRequest plan, string? referenceName)
        => plan.Template.Render(plan.Values with { ReferenceImage = referenceName }, _policy, plan.ModelAdapters);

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
        string graph, int count, string promptId, bool hasReference, CancellationToken cancellationToken)
    {
        try
        {
            var accepted = await _api.SubmitAsync(graph, _clientId, promptId, cancellationToken).ConfigureAwait(false);
            return CreateHandle(accepted, count, hasReference);
        }
        catch (ComfyUiException exception) when (exception.IsOutcomeUnknown)
        {
            // The job may have been accepted: hand back the id so the caller reconciles instead of submitting again.
            exception.Handle = CreateHandle(promptId, count, hasReference);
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
        GenerationJobHandle handle, ComfyUiHistory history, int count, CancellationToken cancellationToken)
    {
        if (history.Files.Count < count)
        {
            throw new ComfyUiException(
                $"ComfyUI returned {history.Files.Count} of the {count} requested images.",
                ComfyUiErrorCategory.InvalidOutput,
                handle: handle);
        }

        var images = new List<GeneratedImage>();
        foreach (var file in history.Files.Take(count))
        {
            try
            {
                var downloaded = await _downloader.DownloadAsync(file, cancellationToken).ConfigureAwait(false);
                images.Add(new GeneratedImage(downloaded.Content, downloaded.ContentType, ProviderRequestId: handle.ProviderRequestId).WithDimensionsFromContent());
            }
            catch (ComfyUiException exception)
            {
                exception.Handle ??= handle;
                throw;
            }
        }

        return new ImageGenerationResult(
            images, ComfyUiOptions.ProviderName, string.IsNullOrWhiteSpace(_options.Checkpoint) ? null : _options.Checkpoint);
    }

    private GenerationJobHandle CreateHandle(string promptId, int count, bool hasReference = false)
    {
        var providerData = new Dictionary<string, string>
        {
            [ClientIdKey] = _clientId,
            [CountKey] = count.ToString(System.Globalization.CultureInfo.InvariantCulture),
            [ScopeFingerprintKey] = _scopeFingerprint
        };
        if (hasReference)
        {
            providerData[HasReferenceKey] = "true";
        }

        return new GenerationJobHandle(
            promptId,
            ComfyUiOptions.ProviderName,
            string.IsNullOrWhiteSpace(_options.Checkpoint) ? null : _options.Checkpoint,
            providerData);
    }

    private static bool HasReference(GenerationJobHandle handle)
        => handle.ProviderData is not null
            && handle.ProviderData.TryGetValue(HasReferenceKey, out var value)
            && string.Equals(value, "true", StringComparison.Ordinal);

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

    // A job that ran out of GPU memory can succeed later, so it is transient (unverified).
    private static ComfyUiException ExecutionFailed(ComfyUiHistory history)
        => new(
            $"ComfyUI failed the job ({history.FailureCode}): {history.FailureMessage}",
            history.FailureMessage?.Contains("out of memory", StringComparison.OrdinalIgnoreCase) == true
                ? ComfyUiErrorCategory.Unavailable
                : ComfyUiErrorCategory.ExecutionFailed);
}
