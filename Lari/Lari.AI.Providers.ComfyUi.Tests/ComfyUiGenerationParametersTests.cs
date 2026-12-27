using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Lari.AI.Core.Generation.Domain;
using Lari.AI.Providers.ComfyUi.Configuration;
using Lari.AI.Testing.Http;
using Xunit;
using static Lari.AI.Providers.ComfyUi.Tests.ComfyUiTestSupport;

namespace Lari.AI.Providers.ComfyUi.Tests;

/// <summary>What a generated image says about how it was made, and where the negative prompt of a request goes.</summary>
public sealed class ComfyUiGenerationParametersTests
{
    private const string Unet = "flux-2-klein-4b.safetensors";
    private const string Clip = "qwen_3_4b.safetensors";
    private const string Vae = "flux2-vae.safetensors";

    private static ImageGenerationRequest Request(string? negative = null)
        => new("a quiet harbor at dawn", []) { NegativePrompt = negative, Seed = 42 };

    private static JsonNode Graph(FakeComfyServer server) => server.LastSubmitBody!["prompt"]!;

    private static ComfyUiHostPolicy FluxPolicy()
    {
        var policy = new ComfyUiHostPolicy { AllowedDiffusionModels = [Unet], AllowedTextEncoders = [Clip], AllowedVaes = [Vae] };
        policy.AllowClassTypePreset(ComfyUiHostPolicy.Flux2UnetPreset);
        return policy;
    }

    private static ComfyUiOptions FluxOptions(Action<ComfyUiOptions>? configure = null)
        => Options(o =>
        {
            o.WorkflowTemplate = FixtureFile.ReadText("workflow-flux2-klein-4b-distilled.json");
            o.Steps = 4;
            o.Cfg = 1.0;
            configure?.Invoke(o);
        });

    [Fact]
    public async Task SdxlPutsTheNegativePromptOfTheRequestInTheNegativeEncodeNode_AndReportsItApplied()
    {
        var server = new FakeComfyServer();

        var result = await server.Client().GenerateAsync(Request("blurry, extra fingers"));

        var graph = Graph(server);
        Assert.Equal("blurry, extra fingers", (string)graph["7"]!["inputs"]!["text"]!);
        Assert.Equal("a quiet harbor at dawn, high quality", (string)graph["6"]!["inputs"]!["text"]!);
        var parameters = Assert.Single(result.Images).Parameters!;
        Assert.Equal("blurry, extra fingers", parameters.NegativePrompt);
        Assert.True(parameters.NegativePromptApplied);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public async Task TheConfiguredNegativePromptIsTheDefault_AndTheRequestWinsOverIt()
    {
        var withDefault = new FakeComfyServer();
        var defaulted = await withDefault.Client(Options(o => o.NegativePrompt = "watermark")).GenerateAsync(Request());
        var overridden = new FakeComfyServer();
        await overridden.Client(Options(o => o.NegativePrompt = "watermark")).GenerateAsync(Request("blurry"));

        Assert.Equal("watermark", (string)Graph(withDefault)["7"]!["inputs"]!["text"]!);
        Assert.Equal("watermark", defaulted.Images[0].Parameters!.NegativePrompt);
        Assert.Equal("blurry", (string)Graph(overridden)["7"]!["inputs"]!["text"]!);
    }

    [Fact]
    public async Task ANegativePromptHasItsParenthesesEscapedLikeThePrompt()
    {
        var server = new FakeComfyServer();

        await server.Client().GenerateAsync(Request("bad (anatomy)"));

        Assert.Equal("bad \\(anatomy\\)", (string)Graph(server)["7"]!["inputs"]!["text"]!);
    }

    [Fact]
    public async Task WithoutANegativePromptNothingIsReportedAsSentOrApplied()
    {
        var server = new FakeComfyServer();

        var result = await server.Client().GenerateAsync(Request());

        var parameters = result.Images[0].Parameters!;
        Assert.Null(parameters.NegativePrompt);
        Assert.False(parameters.NegativePromptApplied);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public async Task EveryImageCarriesTheStepsCfgSamplerSchedulerTemplateAndGraphHashThatWereSubmitted()
    {
        var server = new FakeComfyServer();
        var options = Options(o => { o.Steps = 28; o.Cfg = 5.5; o.Sampler = "dpmpp_2m"; o.WorkflowTemplateId = "sdxl-base-v1"; });

        var result = await server.Client(options).GenerateAsync(Request());

        var parameters = result.Images[0].Parameters!;
        Assert.Equal(28, parameters.Steps);
        Assert.Equal(5.5, parameters.Cfg);
        Assert.Equal("dpmpp_2m", parameters.Sampler);
        Assert.Equal("normal", parameters.Scheduler);
        Assert.Equal("sdxl-base-v1", parameters.WorkflowTemplateId);
        var sent = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Graph(server).ToJsonString()))).ToLowerInvariant();
        Assert.Equal(sent, parameters.WorkflowSha256);
        Assert.Empty(parameters.Adapters);
    }

    [Fact]
    public async Task WithoutATemplateIdTheTemplateIsIdentifiedByAFingerprint_AndADifferentJobHasADifferentGraphHash()
    {
        var first = await new FakeComfyServer().Client().GenerateAsync(Request());
        var second = await new FakeComfyServer().Client().GenerateAsync(Request() with { Seed = 43 });

        var a = first.Images[0].Parameters!;
        var b = second.Images[0].Parameters!;
        Assert.StartsWith("sha256-", a.WorkflowTemplateId, StringComparison.Ordinal);
        Assert.Equal(a.WorkflowTemplateId, b.WorkflowTemplateId);
        Assert.NotEqual(a.WorkflowSha256, b.WorkflowSha256);
        Assert.Equal(64, a.WorkflowSha256!.Length);
    }

    [Fact]
    public async Task ThePersonaAdapterIsReportedWithItsNameAndStrengths()
    {
        var server = new FakeComfyServer();
        var id = $"lora:{new string('b', 64)}";

        var result = await server.Client().GenerateAsync(Request() with { ModelAdapters = [new ImageModelAdapter(id, 0.8, 0.6)] });

        var adapter = Assert.Single(result.Images[0].Parameters!.Adapters);
        Assert.Equal($"lari/{new string('b', 64)}.safetensors", adapter.Name);
        Assert.Equal(0.8, adapter.ModelStrength);
        Assert.Equal(0.6, adapter.ClipStrength);
    }

    [Fact]
    public async Task Flux2PutsTheNegativeInTheGraphButReportsItIgnoredBecauseTheDistilledModelRunsWithoutGuidance()
    {
        var server = new FakeComfyServer();

        var result = await server.Client(FluxOptions(), FluxPolicy()).GenerateAsync(Request("blurry"));

        Assert.Equal("blurry", (string)Graph(server)["5"]!["inputs"]!["text"]!);
        var parameters = result.Images[0].Parameters!;
        Assert.Equal("blurry", parameters.NegativePrompt);
        Assert.False(parameters.NegativePromptApplied);
        Assert.Equal(4, parameters.Steps);
        Assert.Equal(1.0, parameters.Cfg);
        Assert.Equal("euler", parameters.Sampler);
        Assert.Equal("Flux2Scheduler", parameters.Scheduler);
        var warning = Assert.Single(result.Warnings);
        Assert.Contains("negative prompt was ignored", warning, StringComparison.Ordinal);
        Assert.Contains("without guidance", warning, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Flux2WithoutANegativePromptSaysNothingAboutIt()
    {
        var server = new FakeComfyServer();

        var result = await server.Client(FluxOptions(), FluxPolicy()).GenerateAsync(Request());

        Assert.Empty(result.Warnings);
        Assert.False(result.Images[0].Parameters!.NegativePromptApplied);
    }

    [Fact]
    public async Task ATemplateWithoutANegativePlaceholderIgnoresTheNegativePromptAndSaysSo()
    {
        const string workflow = """
            {
              "3":{"class_type":"KSampler","inputs":{"seed":"{{seed}}","steps":"{{steps}}","cfg":"{{cfg}}","sampler_name":"{{sampler}}","scheduler":"normal","denoise":1,"model":["4",0],"positive":["6",0],"negative":["6",0],"latent_image":["5",0]}},
              "4":{"class_type":"CheckpointLoaderSimple","inputs":{"ckpt_name":"{{checkpoint}}"}},
              "5":{"class_type":"EmptyLatentImage","inputs":{"width":"{{width}}","height":"{{height}}","batch_size":"{{count}}"}},
              "6":{"class_type":"CLIPTextEncode","inputs":{"text":"{{prompt}}","clip":["4",1]}},
              "8":{"class_type":"VAEDecode","inputs":{"samples":["3",0],"vae":["4",2]}},
              "9":{"class_type":"SaveImage","inputs":{"filename_prefix":"lari","images":["8",0]}}
            }
            """;
        var server = new FakeComfyServer();

        var result = await server.Client(Options(o => o.WorkflowTemplate = workflow)).GenerateAsync(Request("blurry"));

        Assert.False(result.Images[0].Parameters!.NegativePromptApplied);
        Assert.Contains("no {{negative}} placeholder", Assert.Single(result.Warnings), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ADurableJobReturnsTheSameParametersAfterARestart()
    {
        var server = new FakeComfyServer();
        var handle = await server.Client().SubmitAsync(Request("blurry"));

        var result = await server.Client().GetResultAsync(handle);

        var parameters = result.Images[0].Parameters!;
        Assert.Equal("blurry", parameters.NegativePrompt);
        Assert.True(parameters.NegativePromptApplied);
        Assert.Equal(20, parameters.Steps);
        Assert.Equal(64, parameters.WorkflowSha256!.Length);
    }
}
