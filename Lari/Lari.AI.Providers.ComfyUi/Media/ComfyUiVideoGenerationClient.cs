using System.Security.Cryptography;
using Lari.AI.Core.Generation.Domain;
using Lari.AI.Core.Generation.Ports;
using Lari.AI.Providers.ComfyUi.Concurrency;
using Lari.AI.Providers.ComfyUi.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Lari.AI.Providers.ComfyUi.Exceptions;
using Lari.AI.Providers.ComfyUi.Http;
using Lari.AI.Providers.ComfyUi.Workflow;
using Microsoft.Extensions.Options;

namespace Lari.AI.Providers.ComfyUi.Media;

/// <summary>Builds the local video client of the <c>comfyui-video</c> module under the same host rules as the image client.</summary>
public sealed class ComfyUiVideoGenerationClientFactory(
    IHttpClientFactory httpClientFactory,
    IOptions<ComfyUiHostPolicy> hostPolicy,
    ComfyUiConcurrencyGate gate) : IVideoGenerationClientFactory
{
    /// <summary>Name of the module, <c>comfyui-video</c>.</summary>
    public const string Name = "comfyui-video";

    /// <inheritdoc />
    public string ModuleName => Name;

    /// <inheritdoc />
    public IVideoGenerationClient CreateClient(string moduleName, IReadOnlyDictionary<string, string> config)
    {
        var policy = hostPolicy.Value;
        var baseUrl = ModuleConfigReader.Required(config, "BaseUrl");
        ComfyUiImageGenerationClientFactory.EnsureAllowed(baseUrl, policy);
        return new ComfyUiVideoGenerationClient(config, policy, httpClientFactory.CreateClient(ComfyUiServiceExtensions.HttpClientName), gate, null);
    }
}

/// <summary>
/// Image-to-video on a local ComfyUI server (Wan 2.2): one reference image, one job, one video. The operator's workflow
/// template is checked against the host policy before anything is sent. It has no text-to-video mode.
/// </summary>
public sealed class ComfyUiVideoGenerationClient : IVideoGenerationClient, IImageToVideoGenerationClient
{
    private const string ProviderName = "comfyui";
    private const string DefaultSizes = "16:9=832x480,9:16=480x832,1:1=640x640,4:5=576x704";
    private const string DefaultNegative = "static image, blurry, distorted, deformed face, extra limbs, flickering, jitter, text, subtitles, watermark, logo, low quality";

    private readonly ComfyUiHostPolicy _policy;
    private readonly ComfyUiWorkflowTemplate _template;
    private readonly ComfyUiApi _api;
    private readonly ComfyUiImageDownloader _downloader;
    private readonly ComfyUiConcurrencyGate _gate;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly string _hostKey;
    private readonly string _scope;
    private readonly string _negative;
    private readonly IReadOnlyList<(string Ratio, int Width, int Height)> _sizes;
    private readonly int _steps;
    private readonly double _cfg;
    private readonly int _fps;
    private readonly int _maxSeconds;
    private readonly TimeSpan _timeout;

    internal ComfyUiVideoGenerationClient(
        IReadOnlyDictionary<string, string> config,
        ComfyUiHostPolicy policy,
        HttpClient httpClient,
        ComfyUiConcurrencyGate gate,
        Func<TimeSpan, CancellationToken, Task>? delay)
    {
        _policy = policy;
        _gate = gate;
        _delay = delay ?? Task.Delay;
        var options = new ComfyUiOptions
        {
            BaseUrl = ModuleConfigReader.Required(config, "BaseUrl"),
            AuthToken = ModuleConfigReader.Value(config, "AuthToken", string.Empty)
        };
        var baseUrl = ComfyUiBaseUrl.Parse(options.BaseUrl, policy.PrivateHostNames);
        _hostKey = ComfyUiBaseUrl.HostKey(baseUrl);
        _scope = ComfyUiImageGenerationClientFactory.ResolveScope(config);
        _template = ComfyUiWorkflowTemplate.Parse(ModuleConfigReader.Required(config, "WorkflowTemplate"), policy, video: true);
        _negative = ModuleConfigReader.Value(config, "NegativePrompt", DefaultNegative);
        _sizes = ParseSizes(ModuleConfigReader.Value(config, "AspectRatioSizes", DefaultSizes));
        _steps = ModuleConfigReader.Positive(config, "Steps", 20);
        _cfg = ModuleConfigReader.Number(config, "Cfg", 5);
        _fps = ModuleConfigReader.Positive(config, "Fps", 24);
        _maxSeconds = ModuleConfigReader.Positive(config, "MaxSeconds", 5);
        _timeout = TimeSpan.FromSeconds(Math.Min(ModuleConfigReader.Positive(config, "TimeoutSeconds", 1800), Math.Max(1, policy.MaxTimeoutSeconds)));
        var requestTimeout = TimeSpan.FromSeconds(60);
        var sender = new ComfyUiRequestSender(options, baseUrl, httpClient, _delay);
        _api = new ComfyUiApi(sender, requestTimeout);
        _downloader = new ComfyUiImageDownloader(sender, policy.MaxDownloadBytes, requestTimeout);
    }

    /// <inheritdoc />
    public Task<VideoGenerationResult> GenerateAsync(VideoGenerationRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var reference = request.References.FirstOrDefault(item => item.IsMaterialized)
            ?? throw new NotSupportedException("The local video model animates an image: give it a reference image.");
        return GenerateFromImageAsync(
            new VideoImageGenerationRequest(request.Prompt, reference.Content!, reference.ContentType, request.DurationSeconds, request.AspectRatio)
            {
                Seed = request.Seed,
                NegativePrompt = request.NegativePrompt,
                Fps = request.Fps
            },
            cancellationToken);
    }

    /// <inheritdoc />
    public async Task<VideoGenerationResult> GenerateFromImageAsync(VideoImageGenerationRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var reference = new ReferenceAsset("inline:comfyui-video-source", request.ContentType, Content: request.Image);
        var extension = ComfyUiReferenceImage.Validate(reference, _policy);
        var fps = request.Fps ?? _fps;
        var seconds = Math.Clamp(request.DurationSeconds, 1, _maxSeconds);
        // Wan takes 4n+1 frames.
        var frames = (seconds * fps / 4 * 4) + 1;
        var (width, height) = SizeFor(request.AspectRatio);
        var promptId = Guid.NewGuid().ToString("D");
        var values = new ComfyUiRenderValues(
            request.Prompt, request.NegativePrompt ?? _negative,
            request.Seed ?? RandomNumberGenerator.GetInt32(int.MaxValue),
            width, height, string.Empty, 1, _steps, _cfg, "uni_pc",
            OutputPrefix: $"lari-video/{promptId}")
        {
            Frames = frames,
            Fps = fps
        };

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_timeout);
        var token = deadline.Token;
        var uploaded = false;
        var submitted = false;
        var finished = false;
        try
        {
            using var slot = await _gate.AcquireAsync(_hostKey, Math.Max(1, _policy.MaxConcurrency), _scope, 1, _timeout, token).ConfigureAwait(false);
            deadline.CancelAfter(_timeout);
            try
            {
                uploaded = true;
                var name = await _api.UploadReferenceAsync(promptId, reference, extension, token).ConfigureAwait(false);
                var graph = _template.Render(values with { ReferenceImage = name }, _policy);
                submitted = true;
                promptId = await _api.SubmitAsync(graph, $"lari-{Guid.NewGuid():N}", promptId, token).ConfigureAwait(false);
                var history = await WaitAsync(promptId, token).ConfigureAwait(false);
                finished = true;
                var video = await _downloader.DownloadVideoAsync(history.Files[0], token).ConfigureAwait(false);
                return new VideoGenerationResult(
                    new GeneratedVideo(video.Content, video.ContentType, seconds, ProviderRequestId: promptId, HasAudioTrack: false),
                    ProviderName,
                    _template.ResolveModelId(string.Empty));
            }
            finally
            {
                // An abandoned job must not keep the GPU busy after the slot is released.
                if (submitted && !finished)
                {
                    await StopAsync(promptId).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new ComfyUiException(
                "The ComfyUI video job did not finish before the deadline.", ComfyUiErrorCategory.Timeout, innerException: exception);
        }
        finally
        {
            if (uploaded)
            {
                try
                {
                    await _api.DeleteReferenceAsync(promptId, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // The server's TTL cleanup removes an orphaned upload.
                }
            }
        }
    }

    private async Task<ComfyUiHistory> WaitAsync(string promptId, CancellationToken cancellationToken)
    {
        var gone = 0;
        while (true)
        {
            var history = await _api.GetHistoryAsync(promptId, cancellationToken).ConfigureAwait(false);
            if (history.State == GenerationJobState.Completed)
            {
                return history;
            }

            if (history.State == GenerationJobState.Failed)
            {
                throw new ComfyUiException(
                    $"ComfyUI failed the video job ({history.FailureCode}): {history.FailureMessage}", ComfyUiErrorCategory.ExecutionFailed);
            }

            var queue = await _api.GetQueueAsync(cancellationToken).ConfigureAwait(false);
            if (queue.Running.Contains(promptId, StringComparer.Ordinal) || queue.Pending.Contains(promptId, StringComparer.Ordinal))
            {
                gone = 0;
            }
            else if (++gone >= 2)
            {
                throw new ComfyUiException("The ComfyUI video job is neither in the queue nor in the history; it was lost.", ComfyUiErrorCategory.JobLost);
            }

            await _delay(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task StopAsync(string promptId)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            var queue = await _api.GetQueueAsync(limit.Token).ConfigureAwait(false);
            if (queue.Pending.Contains(promptId, StringComparer.Ordinal))
            {
                await _api.DeleteQueuedAsync(promptId, limit.Token).ConfigureAwait(false);
            }
            else if (_policy.AllowInterrupt && queue.RunningCount == 1 && queue.Running.Contains(promptId, StringComparer.Ordinal))
            {
                await _api.InterruptAsync(promptId, limit.Token).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException)
        {
            // Best effort: the original failure is what the caller needs to see.
        }
    }

    private (int Width, int Height) SizeFor(string? aspectRatio)
    {
        var match = _sizes.FirstOrDefault(size => string.Equals(size.Ratio, aspectRatio?.Trim(), StringComparison.Ordinal));
        if (match.Ratio is null)
        {
            if (!string.IsNullOrWhiteSpace(aspectRatio))
            {
                throw new NotSupportedException($"The local video model has no size for the ratio '{aspectRatio}'; add it to AspectRatioSizes.");
            }

            match = _sizes[0];
        }

        return (match.Width, match.Height);
    }

    private static IReadOnlyList<(string Ratio, int Width, int Height)> ParseSizes(string text)
    {
        var sizes = text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(entry =>
            {
                var parts = entry.Split('=', 2, StringSplitOptions.TrimEntries);
                var side = parts.Length == 2 ? parts[1].Split('x', 2) : [];
                return side.Length == 2 && int.TryParse(side[0], out var width) && int.TryParse(side[1], out var height)
                    ? (parts[0], width, height)
                    : throw new ComfyUiException($"AspectRatioSizes entry '{entry}' is not ratio=WIDTHxHEIGHT.", ComfyUiErrorCategory.InvalidWorkflow);
            })
            .ToArray();
        return sizes.Length > 0
            ? sizes
            : throw new ComfyUiException("AspectRatioSizes is empty.", ComfyUiErrorCategory.InvalidWorkflow);
    }
}
