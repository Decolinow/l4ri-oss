using Lari.AI.Core.Generation.Domain;
using Lari.AI.Providers.ComfyUi.Configuration;
using Lari.AI.Providers.ComfyUi.Media;
using Lari.AI.Testing.Http;
using Xunit;

namespace Lari.AI.Providers.ComfyUi.Tests.Live;

/// <summary>
/// Opt-in live contract test against a real ComfyUI server. Skipped unless <c>LARI_TEST_LIVE_COMFYUI=1</c>. It also
/// needs <c>LARI_TEST_LIVE_COMFYUI_BASE_URL</c> (a loopback or private address, or https), the path of a workflow
/// template file in <c>LARI_TEST_LIVE_COMFYUI_WORKFLOW_FILE</c> and the checkpoint file name in
/// <c>LARI_TEST_LIVE_COMFYUI_CHECKPOINT</c>. <c>LARI_TEST_LIVE_COMFYUI_API_KEY</c> is the Bearer token of the reverse
/// proxy and is optional (a server with no proxy needs none). <c>LARI_TEST_LIVE_COMFYUI_MAX_SECONDS</c> caps the run
/// (default 60); a first run that loads the model may need more. A local GPU costs nothing per image, so there is no
/// cost cap. Smoke scenario: generate one small image and check that it is an image.
/// </summary>
public sealed class ComfyUiLiveContractTests
{
    [Fact]
    public async Task GeneratesOneSmallImage()
    {
        var settings = LiveContractSettings.FromEnvironment("comfyui");
        Assert.SkipUnless(settings.Enabled, $"Live contract test is opt-in: set {LiveContractSettings.EnableVariable("comfyui")}=1.");
        var baseUrl = Environment.GetEnvironmentVariable("LARI_TEST_LIVE_COMFYUI_BASE_URL");
        var workflowFile = Environment.GetEnvironmentVariable("LARI_TEST_LIVE_COMFYUI_WORKFLOW_FILE");
        var checkpoint = Environment.GetEnvironmentVariable("LARI_TEST_LIVE_COMFYUI_CHECKPOINT");
        Assert.SkipWhen(string.IsNullOrWhiteSpace(baseUrl), "Set LARI_TEST_LIVE_COMFYUI_BASE_URL.");
        Assert.SkipWhen(string.IsNullOrWhiteSpace(workflowFile) || !File.Exists(workflowFile), "Set LARI_TEST_LIVE_COMFYUI_WORKFLOW_FILE to a workflow template file.");
        Assert.SkipWhen(string.IsNullOrWhiteSpace(checkpoint), "Set LARI_TEST_LIVE_COMFYUI_CHECKPOINT to an allowed checkpoint file name.");

        var options = new ComfyUiOptions
        {
            BaseUrl = baseUrl!,
            AuthToken = Environment.GetEnvironmentVariable(LiveContractSettings.ApiKeyVariable("comfyui")) ?? string.Empty,
            WorkflowTemplate = await File.ReadAllTextAsync(workflowFile!, TestContext.Current.CancellationToken),
            Checkpoint = checkpoint!,
            Width = 512,
            Height = 512,
            Steps = 8,
            TimeoutSeconds = (int)settings.MaxDuration.TotalSeconds
        };
        var policy = new ComfyUiHostPolicy { AllowedBaseUrls = [baseUrl!], AllowedCheckpoints = [checkpoint!] };
        var extraClasses = Environment.GetEnvironmentVariable("LARI_TEST_LIVE_COMFYUI_CLASS_TYPES");
        if (!string.IsNullOrWhiteSpace(extraClasses))
        {
            policy.AllowedClassTypes = [.. ComfyUiHostPolicy.DefaultAllowedClassTypes, .. extraClasses.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)];
        }

        using var limit = settings.CreateTimeLimit();
        using var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false });
        var client = new ComfyUiImageGenerationClient(options, policy, http);

        var result = await client.GenerateAsync(new ImageGenerationRequest("a lighthouse on a calm sea, soft morning light", []), limit.Token);

        var image = Assert.Single(result.Images);
        Assert.Contains(image.ContentType, new[] { "image/png", "image/jpeg", "image/webp" });
        Assert.True(image.Content.Length > 100);
    }

    [Fact]
    public async Task GeneratesOneImg2ImgImageFromARepositoryReference()
    {
        var settings = LiveContractSettings.FromEnvironment("comfyui");
        Assert.SkipUnless(settings.Enabled, $"Live contract test is opt-in: set {LiveContractSettings.EnableVariable("comfyui")}=1.");
        var baseUrl = Environment.GetEnvironmentVariable("LARI_TEST_LIVE_COMFYUI_BASE_URL");
        var checkpoint = Environment.GetEnvironmentVariable("LARI_TEST_LIVE_COMFYUI_CHECKPOINT");
        var referenceFile = Environment.GetEnvironmentVariable("LARI_TEST_LIVE_COMFYUI_REFERENCE_FILE");
        Assert.SkipWhen(string.IsNullOrWhiteSpace(baseUrl), "Set LARI_TEST_LIVE_COMFYUI_BASE_URL.");
        Assert.SkipWhen(string.IsNullOrWhiteSpace(checkpoint), "Set LARI_TEST_LIVE_COMFYUI_CHECKPOINT to an allowed checkpoint file name.");
        Assert.SkipWhen(string.IsNullOrWhiteSpace(referenceFile) || !File.Exists(referenceFile), "Set LARI_TEST_LIVE_COMFYUI_REFERENCE_FILE to a local reference image.");

        var extension = Path.GetExtension(referenceFile!).ToLowerInvariant();
        var contentType = extension switch
        {
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".webp" => "image/webp",
            _ => throw new ArgumentException("The live img2img reference must be PNG, JPEG or WebP.", nameof(referenceFile))
        };
        var options = new ComfyUiOptions
        {
            BaseUrl = baseUrl!,
            AuthToken = Environment.GetEnvironmentVariable(LiveContractSettings.ApiKeyVariable("comfyui")) ?? string.Empty,
            WorkflowTemplate = FixtureFile.ReadText("workflow-sdxl.json"),
            ImageToImageWorkflowTemplate = FixtureFile.ReadText("workflow-img2img.json"),
            ImageToImageDenoise = 0.4,
            Checkpoint = checkpoint!,
            Width = 512,
            Height = 512,
            Steps = 8,
            Cfg = 5,
            TimeoutSeconds = (int)settings.MaxDuration.TotalSeconds
        };
        var policy = new ComfyUiHostPolicy { AllowedBaseUrls = [baseUrl!], AllowedCheckpoints = [checkpoint!] };
        var extraClasses = Environment.GetEnvironmentVariable("LARI_TEST_LIVE_COMFYUI_CLASS_TYPES");
        if (!string.IsNullOrWhiteSpace(extraClasses))
        {
            policy.AllowedClassTypes = [.. ComfyUiHostPolicy.DefaultAllowedClassTypes, .. extraClasses.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)];
        }

        var reference = new ReferenceAsset(
            Path.GetFileName(referenceFile!), contentType,
            Content: await File.ReadAllBytesAsync(referenceFile!, TestContext.Current.CancellationToken));
        using var limit = settings.CreateTimeLimit();
        using var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false });
        var client = new ComfyUiImageGenerationClient(options, policy, http);

        var result = await client.GenerateAsync(
            new ImageGenerationRequest(
                Environment.GetEnvironmentVariable("LARI_TEST_LIVE_COMFYUI_PROMPT")
                    ?? "warm natural-light editorial portrait, preserve the source composition, no text",
                [reference]),
            limit.Token);

        var image = Assert.Single(result.Images);
        Assert.Equal("image/png", image.ContentType);
        Assert.True(image.Content.Length > 100);
    }
}
