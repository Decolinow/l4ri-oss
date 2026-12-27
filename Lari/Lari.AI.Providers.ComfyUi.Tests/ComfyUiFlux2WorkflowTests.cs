using System.Text.Json.Nodes;
using Lari.AI.Core.Generation.Domain;
using Lari.AI.Providers.ComfyUi.Configuration;
using Lari.AI.Providers.ComfyUi.Exceptions;
using Lari.AI.Providers.ComfyUi.Workflow;
using Lari.AI.Testing.Http;
using Xunit;

namespace Lari.AI.Providers.ComfyUi.Tests;

/// <summary>The FLUX.2 klein 4B distilled graph: UNET, text encoder and VAE loaders with a custom-sampler pipeline.</summary>
public sealed class ComfyUiFlux2WorkflowTests
{
    private const string Unet = "flux-2-klein-4b.safetensors";
    private const string Clip = "qwen_3_4b.safetensors";
    private const string Vae = "flux2-vae.safetensors";

    private static string Fixture() => FixtureFile.ReadText("workflow-flux2-klein-4b-distilled.json");

    private static ComfyUiHostPolicy Policy(bool preset = true, bool models = true)
    {
        var policy = new ComfyUiHostPolicy();
        if (preset)
        {
            policy.AllowClassTypePreset(ComfyUiHostPolicy.Flux2UnetPreset);
        }

        if (models)
        {
            policy.AllowedDiffusionModels = [Unet];
            policy.AllowedTextEncoders = [Clip];
            policy.AllowedVaes = [Vae];
        }

        return policy;
    }

    private static ComfyUiRenderValues Values() => new("a quiet harbor", "", 77, 1024, 768, "", 1, 4, 1.0, "euler");

    private static string Persona() => $"lora:{new string('c', 64)}";

    [Fact]
    public void Parse_TodayTheDefaultPolicyRefusesTheGraphBecauseItsNodesAreNotOnTheAllowlist()
    {
        var exception = Assert.Throws<ComfyUiException>(() => ComfyUiWorkflowTemplate.Parse(Fixture(), new ComfyUiHostPolicy()));

        Assert.Contains("UNETLoader", exception.Message, StringComparison.Ordinal);
        Assert.Contains("allowlist", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Parse_TheDefaultAllowlistStaysClosedToEveryFlux2Node()
    {
        foreach (var classType in ComfyUiHostPolicy.Flux2UnetClassTypes)
        {
            Assert.DoesNotContain(classType, ComfyUiHostPolicy.DefaultAllowedClassTypes);
        }
    }

    [Fact]
    public void Parse_WithThePresetAndTheModelFilesListedAcceptsTheGraphWithItsTypedPlaceholders()
    {
        var template = ComfyUiWorkflowTemplate.Parse(Fixture(), Policy());

        foreach (var placeholder in new[] { "prompt", "negative", "seed", "steps", "cfg", "width", "height" })
        {
            Assert.True(template.Uses(placeholder), placeholder);
        }

        Assert.Contains("SamplerCustomAdvanced", template.ClassTypes);
        Assert.Equal(Unet, template.ResolveModelId(string.Empty));
    }

    [Theory]
    [InlineData("UNETLoader")]
    [InlineData("CLIPLoader")]
    [InlineData("VAELoader")]
    [InlineData("CFGGuider")]
    [InlineData("Flux2Scheduler")]
    [InlineData("SamplerCustomAdvanced")]
    [InlineData("KSamplerSelect")]
    [InlineData("RandomNoise")]
    [InlineData("EmptyFlux2LatentImage")]
    public void Parse_EachNodeOfThePresetIsNeededAndNamedWhenMissing(string classType)
    {
        var policy = Policy();
        policy.AllowedClassTypes = [.. policy.AllowedClassTypes.Where(type => type != classType)];

        var exception = Assert.Throws<ComfyUiException>(() => ComfyUiWorkflowTemplate.Parse(Fixture(), policy));

        Assert.Contains(classType, exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("unet_name")]
    [InlineData("clip_name")]
    [InlineData("vae_name")]
    public void Parse_ThePresetDoesNotOpenModelFiles_EveryLoaderFileMustBeOnItsHostAllowlist(string input)
    {
        var policy = Policy();
        switch (input)
        {
            case "unet_name": policy.AllowedDiffusionModels = ["other.safetensors"]; break;
            case "clip_name": policy.AllowedTextEncoders = ["other.safetensors"]; break;
            default: policy.AllowedVaes = ["other.safetensors"]; break;
        }

        var exception = Assert.Throws<ComfyUiException>(() => ComfyUiWorkflowTemplate.Parse(Fixture(), policy));

        Assert.Contains(input, exception.Message, StringComparison.Ordinal);
        Assert.Contains("host allowlist", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Parse_ThePresetWithoutModelAllowlistsRefusesEveryLoader()
        => Assert.Throws<ComfyUiException>(() => ComfyUiWorkflowTemplate.Parse(Fixture(), Policy(models: false)));

    [Theory]
    [InlineData("../flux-2-klein-4b.safetensors")]
    [InlineData("/etc/flux.safetensors")]
    [InlineData("models\\flux.safetensors")]
    public void Parse_AModelNameThatEscapesTheModelFolderIsRefusedEvenWhenListed(string name)
    {
        var policy = Policy();
        policy.AllowedDiffusionModels = [name];
        var json = Fixture().Replace(Unet, name.Replace("\\", "\\\\", StringComparison.Ordinal), StringComparison.Ordinal);

        var exception = Assert.Throws<ComfyUiException>(() => ComfyUiWorkflowTemplate.Parse(json, policy));

        Assert.Contains("safe relative name", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Parse_AnUnlistedNodeClassIsStillRefusedWithThePreset()
    {
        var json = Fixture().Replace("KSamplerSelect", "ExecutePythonNode", StringComparison.Ordinal);

        var exception = Assert.Throws<ComfyUiException>(() => ComfyUiWorkflowTemplate.Parse(json, Policy()));

        Assert.Contains("ExecutePythonNode", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Parse_TheStepsPlaceholderIsStillRefusedOutsideItsTypedInput()
    {
        var json = Fixture().Replace("\"sampler_name\": \"euler\"", "\"sampler_name\": \"{{steps}}\"", StringComparison.Ordinal);

        Assert.Throws<ComfyUiException>(() => ComfyUiWorkflowTemplate.Parse(json, Policy()));
    }

    [Fact]
    public void Render_FillsSeedStepsCfgAndSizeInTheCustomSamplerNodes()
    {
        var template = ComfyUiWorkflowTemplate.Parse(Fixture(), Policy());

        var graph = (JsonObject)JsonNode.Parse(template.Render(Values() with { Cfg = 1.5 }, Policy()))!;

        Assert.Equal(77, (long)graph["10"]!["inputs"]!["noise_seed"]!);
        Assert.Equal(4, (int)graph["8"]!["inputs"]!["steps"]!);
        Assert.Equal(1024, (int)graph["8"]!["inputs"]!["width"]!);
        Assert.Equal(768, (int)graph["7"]!["inputs"]!["height"]!);
        Assert.Equal(1.5, (double)graph["6"]!["inputs"]!["cfg"]!);
        Assert.Equal("a quiet harbor", (string)graph["4"]!["inputs"]!["text"]!);
    }

    [Fact]
    public void Render_TheGenerationBudgetsStillApplyToTheCustomSamplerGraph()
    {
        var template = ComfyUiWorkflowTemplate.Parse(Fixture(), Policy());
        var small = Policy();
        small.MaxPixels = 500_000;

        Assert.Throws<ComfyUiException>(() => template.Render(Values(), small));
        Assert.Throws<ComfyUiException>(() => template.Render(Values() with { Steps = 200 }, Policy()));
    }

    [Fact]
    public void Render_PersonaLoraIsInsertedAfterTheUnetAndFeedsEveryModelConsumer()
    {
        var policy = Policy();
        var template = ComfyUiWorkflowTemplate.Parse(Fixture(), policy);

        var graph = (JsonObject)JsonNode.Parse(template.Render(Values(), policy, [new ImageModelAdapter(Persona(), 0.8, 0.0)]))!;

        var loader = Assert.Single(graph, pair => (string?)pair.Value?["class_type"] == "LoraLoaderModelOnly");
        Assert.DoesNotContain(graph, pair => (string?)pair.Value?["class_type"] == "LoraLoader");
        Assert.Equal($"lari/{new string('c', 64)}.safetensors", (string?)loader.Value!["inputs"]!["lora_name"]);
        Assert.Equal(0.8, (double)loader.Value["inputs"]!["strength_model"]!);
        Assert.Null(loader.Value["inputs"]!["strength_clip"]);
        Assert.Equal("1", (string?)loader.Value["inputs"]!["model"]![0]);
        Assert.Equal(loader.Key, (string?)graph["6"]!["inputs"]!["model"]![0]);
        // The text encoder is untouched: a FLUX.2 persona LoRA is a diffusion-model adapter only.
        Assert.Equal("2", (string?)graph["4"]!["inputs"]!["clip"]![0]);
    }

    [Fact]
    public void Render_EvaluationLoraIdLoadsFromTheEvaluationFolder()
    {
        var policy = Policy();
        var template = ComfyUiWorkflowTemplate.Parse(Fixture(), policy);
        ImageModelAdapter[] adapters = [new($"lora-eval:{new string('C', 64)}", 0.8, 0.0)];

        var graph = (JsonObject)JsonNode.Parse(template.Render(Values(), policy, adapters))!;

        var expected = $"lari-eval/{new string('c', 64)}.safetensors";
        var loader = Assert.Single(graph, pair => (string?)pair.Value?["class_type"] == "LoraLoaderModelOnly");
        Assert.Equal(expected, (string?)loader.Value!["inputs"]!["lora_name"]);
        Assert.Equal(expected, template.PersonaLoader(adapters)?.FileName);
    }

    [Theory]
    [InlineData("lora:lari-eval/")]
    [InlineData("lora-eval:../")]
    [InlineData("lari-eval/")]
    public void Render_EvaluationFolderCannotBeNamedByAnythingButTheEvaluationId(string prefix)
    {
        var policy = Policy();
        var template = ComfyUiWorkflowTemplate.Parse(Fixture(), policy);

        Assert.Throws<ComfyUiException>(() => template.Render(Values(), policy, [new ImageModelAdapter(prefix + new string('c', 64))]));
    }

    [Fact]
    public void Render_PersonaLoraNeedsItsOwnClassOnTheHostAllowlist()
    {
        var policy = Policy();
        policy.AllowedClassTypes = [.. policy.AllowedClassTypes.Where(type => type != "LoraLoaderModelOnly")];
        var template = ComfyUiWorkflowTemplate.Parse(Fixture(), policy);

        var exception = Assert.Throws<ComfyUiException>(() => template.Render(Values(), policy, [new ImageModelAdapter(Persona())]));

        Assert.Contains("LoraLoaderModelOnly", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(2.1)]
    [InlineData(-0.1)]
    [InlineData(double.NaN)]
    public void Render_PersonaLoraStrengthMustBeFiniteAndBetweenZeroAndTwo(double strength)
    {
        var policy = Policy();
        var template = ComfyUiWorkflowTemplate.Parse(Fixture(), policy);

        Assert.Throws<ComfyUiException>(() => template.Render(Values(), policy, [new ImageModelAdapter(Persona(), strength, 0)]));
    }

    [Fact]
    public void Render_PersonaLoraIsChainedInFrontOfALoraLoaderTheTemplateAlreadyHas()
    {
        var policy = Policy();
        policy.AllowedLoras = ["styles/editorial.safetensors"];
        var json = Fixture().Replace(
            "\"6\": {",
            "\"20\": { \"class_type\": \"LoraLoaderModelOnly\", \"inputs\": { \"model\": [\"1\", 0], \"lora_name\": \"styles/editorial.safetensors\", \"strength_model\": 0.5 } },\n  \"6\": {",
            StringComparison.Ordinal);
        var template = ComfyUiWorkflowTemplate.Parse(json, policy);

        var graph = JsonNode.Parse(template.Render(Values(), policy, [new ImageModelAdapter(Persona())]))!;

        Assert.Equal("1", (string)graph["21"]!["inputs"]!["model"]![0]!);
        Assert.Equal("21", (string)graph["20"]!["inputs"]!["model"]![0]!);
    }

    [Fact]
    public void Render_PersonaLoraNeedsExactlyOneUnetLoaderAndAModelConsumer()
    {
        var policy = Policy();
        var two = Fixture().Replace("\"2\": {", "\"20\": { \"class_type\": \"UNETLoader\", \"inputs\": { \"unet_name\": \"" + Unet + "\", \"weight_dtype\": \"default\" } },\n  \"2\": {", StringComparison.Ordinal);
        var noConsumer = Fixture().Replace("\"model\": [\"1\", 0], ", string.Empty, StringComparison.Ordinal);

        var first = Assert.Throws<ComfyUiException>(() => ComfyUiWorkflowTemplate.Parse(two, policy).Render(Values(), policy, [new ImageModelAdapter(Persona())]));
        var second = Assert.Throws<ComfyUiException>(() => ComfyUiWorkflowTemplate.Parse(noConsumer, policy).Render(Values(), policy, [new ImageModelAdapter(Persona())]));

        Assert.Contains("exactly one", first.Message, StringComparison.Ordinal);
        Assert.Contains("MODEL output", second.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Render_PersonaLoraStillNeedsACheckpointOrUnetLoader()
    {
        var policy = Policy();
        policy.AllowedClassTypes = [.. policy.AllowedClassTypes, "LoraLoader"];
        var json = Fixture().Replace("UNETLoader", "DiffusionModelLoader", StringComparison.Ordinal);
        policy.AllowedClassTypes = [.. policy.AllowedClassTypes, "DiffusionModelLoader"];
        policy.AllowedDiffusionModels = [Unet];
        var template = ComfyUiWorkflowTemplate.Parse(json.Replace("unet_name", "model_name", StringComparison.Ordinal), policy);

        var exception = Assert.Throws<ComfyUiException>(() => template.Render(Values(), policy, [new ImageModelAdapter(Persona())]));

        Assert.Contains("CheckpointLoaderSimple or UNETLoader", exception.Message, StringComparison.Ordinal);
    }
}
