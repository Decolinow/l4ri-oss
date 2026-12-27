using System.Text.Json.Nodes;
using Lari.AI.Providers.ComfyUi.Configuration;
using Lari.AI.Providers.ComfyUi.Exceptions;
using Lari.AI.Providers.ComfyUi.Workflow;
using Lari.AI.Core.Generation.Domain;
using Lari.AI.Testing.Http;
using Xunit;

namespace Lari.AI.Providers.ComfyUi.Tests;

public sealed class ComfyUiWorkflowTemplateTests
{
    private const string Checkpoint = "sd_xl_base_1.0.safetensors";

    private static ComfyUiHostPolicy Policy() => new() { AllowedCheckpoints = [Checkpoint] };

    private static string Fixture() => FixtureFile.ReadText("workflow-sdxl.json");

    private static string WorkflowWithModelFile(string classType, string inputName, string fileName)
    {
        var workflow = new JsonObject
        {
            ["1"] = new JsonObject
            {
                ["class_type"] = classType,
                ["inputs"] = new JsonObject { [inputName] = fileName }
            },
            ["2"] = new JsonObject
            {
                ["class_type"] = "CLIPTextEncode",
                ["inputs"] = new JsonObject { ["text"] = "{{prompt}}" }
            },
            ["3"] = new JsonObject
            {
                ["class_type"] = "SaveImage",
                ["inputs"] = new JsonObject { ["filename_prefix"] = "persona" }
            }
        };

        return workflow.ToJsonString();
    }

    private static ComfyUiRenderValues Values(Action<Dictionary<string, object>>? tweak = null) => new(
        "a quiet harbor at dawn", "blurry", 42, 1024, 1024, Checkpoint, 1, 20, 7.0, "euler");

    private static ComfyUiException ParseFails(string json)
        => Assert.Throws<ComfyUiException>(() => ComfyUiWorkflowTemplate.Parse(json, Policy()));

    [Theory]
    [InlineData("UNETLoader", "unet_name", "z_image_turbo_nvfp4.safetensors")]
    [InlineData("UNETLoader", "model_name", "unapproved-model.safetensors")]
    [InlineData("CLIPLoader", "clip_name", "qwen_3_4b_fp4_mixed.safetensors")]
    [InlineData("DualCLIPLoader", "clip_name1", "unapproved-encoder.safetensors")]
    [InlineData("VAELoader", "vae_name", "ae.safetensors")]
    [InlineData("LoraLoader", "lora_name", "unapproved-style.safetensors")]
    public void Parse_RejectsModelFilesThatAreNotOnTheirCategoryAllowlist(string classType, string inputName, string fileName)
    {
        var policy = Policy();
        policy.AllowedClassTypes = [.. ComfyUiHostPolicy.DefaultAllowedClassTypes, classType];

        var exception = Assert.Throws<ComfyUiException>(() => ComfyUiWorkflowTemplate.Parse(
            WorkflowWithModelFile(classType, inputName, fileName), policy));

        Assert.Contains("host allowlist", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("UNETLoader", "unet_name", "z_image_turbo_nvfp4.safetensors")]
    [InlineData("CLIPLoader", "clip_name", "qwen_3_4b_fp4_mixed.safetensors")]
    [InlineData("VAELoader", "vae_name", "ae.safetensors")]
    [InlineData("LoraLoader", "lora_name", "styles/editorial.safetensors")]
    public void Parse_AllowsModelFilesThatExactlyMatchTheirCategoryAllowlist(string classType, string inputName, string fileName)
    {
        var policy = Policy();
        policy.AllowedClassTypes = [.. ComfyUiHostPolicy.DefaultAllowedClassTypes, classType];
        switch (inputName)
        {
            case "unet_name": policy.AllowedDiffusionModels = [fileName]; break;
            case "clip_name": policy.AllowedTextEncoders = [fileName]; break;
            case "vae_name": policy.AllowedVaes = [fileName]; break;
            case "lora_name": policy.AllowedLoras = [fileName]; break;
            default: throw new ArgumentOutOfRangeException(nameof(inputName));
        }

        Assert.NotNull(ComfyUiWorkflowTemplate.Parse(
            WorkflowWithModelFile(classType, inputName, fileName), policy));
    }

    private static string Mutate(Action<JsonObject> change)
    {
        var root = (JsonObject)JsonNode.Parse(Fixture())!;
        change(root);
        return root.ToJsonString();
    }

    [Fact]
    public void Render_PutsTypedValuesIntoTheTree()
    {
        var template = ComfyUiWorkflowTemplate.Parse(Fixture(), Policy());

        var graph = (JsonObject)JsonNode.Parse(template.Render(Values(), Policy()))!;

        Assert.Equal(42, (long)graph["3"]!["inputs"]!["seed"]!);
        Assert.Equal(20, (int)graph["3"]!["inputs"]!["steps"]!);
        Assert.Equal(7.0, (double)graph["3"]!["inputs"]!["cfg"]!);
        Assert.Equal("euler", (string)graph["3"]!["inputs"]!["sampler_name"]!);
        Assert.Equal(Checkpoint, (string)graph["4"]!["inputs"]!["ckpt_name"]!);
        Assert.Equal(1024, (int)graph["5"]!["inputs"]!["width"]!);
        Assert.Equal(1, (int)graph["5"]!["inputs"]!["batch_size"]!);
        Assert.Equal("a quiet harbor at dawn, high quality", (string)graph["6"]!["inputs"]!["text"]!);
        Assert.Equal("blurry", (string)graph["7"]!["inputs"]!["text"]!);
        // Links stay links.
        Assert.IsType<JsonArray>(graph["3"]!["inputs"]!["model"]);
    }

    [Fact]
    public void Render_AppliesPersonaLoraToCheckpointModelAndClipConnections()
    {
        var template = ComfyUiWorkflowTemplate.Parse(Fixture(), Policy());
        var sha256 = new string('a', 64);

        var graph = (JsonObject)JsonNode.Parse(template.Render(
            Values(), Policy(), [new ImageModelAdapter($"lora:{sha256}", 0.72, 0.68)]))!;

        var loader = Assert.Single(graph, pair => (string?)pair.Value?["class_type"] == "LoraLoader");
        var loaderId = loader.Key;
        Assert.Equal($"lari/{sha256}.safetensors", (string?)loader.Value?["inputs"]?["lora_name"]);
        Assert.Equal(0.72, (double)loader.Value!["inputs"]!["strength_model"]!);
        Assert.Equal(0.68, (double)loader.Value!["inputs"]!["strength_clip"]!);
        Assert.Equal(loaderId, (string?)graph["3"]?["inputs"]?["model"]?[0]);
        Assert.Equal(loaderId, (string?)graph["6"]?["inputs"]?["clip"]?[0]);
        Assert.Equal(loaderId, (string?)graph["7"]?["inputs"]?["clip"]?[0]);
        Assert.Equal("4", (string?)graph["8"]?["inputs"]?["vae"]?[0]);
    }

    [Fact]
    public void Render_RejectsInvalidPersonaLoraIdsAndStrengths()
    {
        var template = ComfyUiWorkflowTemplate.Parse(Fixture(), Policy());

        Assert.Throws<ComfyUiException>(() => template.Render(
            Values(), Policy(), [new ImageModelAdapter("lora:../unsafe")]));
        Assert.Throws<ComfyUiException>(() => template.Render(
            Values(), Policy(), [new ImageModelAdapter($"lora:{new string('b', 64)}", 2.1)]));
    }

    [Fact]
    public void Render_Img2ImgSubstitutesTheReferenceNameAndDenoiseAsTypedValues()
    {
        var template = ComfyUiWorkflowTemplate.Parse(FixtureFile.ReadText("workflow-img2img.json"), Policy());

        var graph = (JsonObject)JsonNode.Parse(template.Render(
            Values() with { ReferenceImage = "lari_ref_01234567-abcd.png", Denoise = 0.38 },
            Policy()))!;

        Assert.Equal("lari_ref_01234567-abcd.png", (string)graph["4"]!["inputs"]!["image"]!);
        Assert.Equal(0.38, (double)graph["7"]!["inputs"]!["denoise"]!);
        Assert.Equal("number", JsonValueKindOf(graph["7"]!["inputs"]!["denoise"]!));
    }

    [Fact]
    public void Parse_Img2ImgRequiresReferenceAndDenoiseInTheirSpecificNodes()
    {
        var fixture = FixtureFile.ReadText("workflow-img2img.json");

        Assert.Throws<ComfyUiException>(() => ComfyUiWorkflowTemplate.Parse(
            fixture.Replace("\"denoise\": \"{{denoise}}\"", "\"denoise\": 0.45", StringComparison.Ordinal),
            Policy()));
        Assert.Throws<ComfyUiException>(() => ComfyUiWorkflowTemplate.Parse(
            fixture.Replace("\"class_type\": \"LoadImage\"", "\"class_type\": \"ImageScale\"", StringComparison.Ordinal),
            Policy()));
        Assert.Throws<ComfyUiException>(() => ComfyUiWorkflowTemplate.Parse(
            fixture.Replace("\"image\": \"{{reference_image_1}}\"", "\"filename_prefix\": \"{{reference_image_1}}\"", StringComparison.Ordinal),
            Policy()));
    }

    [Fact]
    public void Render_NumbersStayNumbers_AndPromptTextCannotBreakTheJson()
    {
        var template = ComfyUiWorkflowTemplate.Parse(Fixture(), Policy());
        var hostile = "\"}, \"99\": {\"class_type\": \"LoadImage\"} //\\ {{checkpoint}} {{seed}}";

        var json = template.Render(Values() with { Prompt = hostile }, Policy());
        var graph = (JsonObject)JsonNode.Parse(json)!;

        Assert.Equal(7, graph.Count);
        Assert.False(graph.ContainsKey("99"));
        Assert.Equal(hostile + ", high quality", (string)graph["6"]!["inputs"]!["text"]!);
        Assert.Equal("number", JsonValueKindOf(graph["3"]!["inputs"]!["seed"]!));
    }

    private static string JsonValueKindOf(JsonNode node)
        => node.GetValueKind().ToString().ToLowerInvariant();

    [Fact]
    public void Parse_RefusesBlankInvalidAndOversizedTemplates()
    {
        ParseFails(" ");
        ParseFails("{ not json");
        ParseFails("[]");
        ParseFails("{}");
        var small = new ComfyUiHostPolicy { AllowedCheckpoints = [Checkpoint], MaxTemplateBytes = 100 };
        Assert.Throws<ComfyUiException>(() => ComfyUiWorkflowTemplate.Parse(Fixture(), small));
    }

    [Fact]
    public void Parse_RefusesAClassTypeOutsideTheAllowlist()
    {
        var json = Mutate(root => root["8"]!["class_type"] = "UntrustedCustomNode");
        Assert.Contains("allowlist", ParseFails(json).Message);

        var custom = Mutate(root => root["8"]!["class_type"] = "SomeCustomNode");
        Assert.Contains("SomeCustomNode", ParseFails(custom).Message);
    }

    [Fact]
    public void Parse_AcceptsAClassTypeTheHostAdds()
    {
        var json = Mutate(root => root["8"]!["class_type"] = "VAEDecodeTiled");
        var policy = Policy();
        policy.AllowedClassTypes = [.. ComfyUiHostPolicy.DefaultAllowedClassTypes, "VAEDecodeTiled"];

        Assert.NotNull(ComfyUiWorkflowTemplate.Parse(json, policy));
    }

    [Fact]
    public void Parse_RefusesNodesWithoutClassTypeOrInputs()
    {
        ParseFails(Mutate(root => ((JsonObject)root["9"]!).Remove("class_type")));
        ParseFails(Mutate(root => ((JsonObject)root["9"]!).Remove("inputs")));
    }

    [Fact]
    public void Parse_RequiresASaveImageNodeAndThePromptPlaceholder()
    {
        ParseFails(Mutate(root => root.Remove("9")));
        ParseFails(Mutate(root => root["6"]!["inputs"]!["text"] = "a fixed prompt"));
    }

    [Theory]
    [InlineData("steps", 0)]
    [InlineData("steps", 500)]
    [InlineData("cfg", 99)]
    [InlineData("cfg", -1)]
    [InlineData("denoise", 2)]
    public void Parse_RefusesLiteralNumbersOutOfRange(string input, int value)
    {
        var json = Mutate(root => root["3"]!["inputs"]![input] = value);
        Assert.Contains("out of range", ParseFails(json).Message);
    }

    [Fact]
    public void Parse_RefusesLiteralSizesThatAreNotMultiplesOfEightOrBatchOverTheCap()
    {
        ParseFails(Mutate(root => root["5"]!["inputs"]!["width"] = 1000 + 3));
        ParseFails(Mutate(root => root["5"]!["inputs"]!["batch_size"] = 50));
    }

    [Fact]
    public void Parse_RefusesALiteralCheckpointOutsideTheAllowlist()
    {
        var json = Mutate(root => root["4"]!["inputs"]!["ckpt_name"] = "other.safetensors");
        Assert.Contains("checkpoint", ParseFails(json).Message);

        var allowed = Mutate(root => root["4"]!["inputs"]!["ckpt_name"] = Checkpoint);
        Assert.NotNull(ComfyUiWorkflowTemplate.Parse(allowed, Policy()));
    }

    [Theory]
    [InlineData("../../etc/passwd")]
    [InlineData("/etc/passwd")]
    [InlineData("C:\\models\\x.safetensors")]
    [InlineData("..\\x.safetensors")]
    public void Parse_RefusesUnsafeFixedFileNames(string name)
    {
        var json = Mutate(root => root["9"]!["inputs"]!["filename_prefix"] = name);
        Assert.Contains("safe relative name", ParseFails(json).Message);
    }

    [Fact]
    public void Parse_RefusesPlaceholdersInTheWrongPlace()
    {
        // A text placeholder must not fill a file input.
        ParseFails(Mutate(root => root["9"]!["inputs"]!["filename_prefix"] = "{{prompt}}"));
        // A text placeholder must not fill a typed input.
        ParseFails(Mutate(root => root["3"]!["inputs"]!["seed"] = "{{prompt}}"));
        // A typed placeholder must fill its own input, as the whole value.
        ParseFails(Mutate(root => root["5"]!["inputs"]!["width"] = "{{height}}"));
        ParseFails(Mutate(root => root["4"]!["inputs"]!["ckpt_name"] = "models/{{checkpoint}}"));
        ParseFails(Mutate(root => root["6"]!["inputs"]!["text"] = "{{prompt}} {{seed}}"));
        // Unknown and malformed placeholders.
        ParseFails(Mutate(root => root["6"]!["inputs"]!["text"] = "{{prompt}} {{secret}}"));
        ParseFails(Mutate(root => root["6"]!["inputs"]!["text"] = "{{prompt}} {{broken"));
    }

    [Fact]
    public void Parse_RefusesBadLinksAndNestedObjects()
    {
        ParseFails(Mutate(root => root["8"]!["inputs"]!["samples"] = new JsonArray("77", 0)));
        ParseFails(Mutate(root => root["8"]!["inputs"]!["samples"] = new JsonArray("3")));
        ParseFails(Mutate(root => root["8"]!["inputs"]!["extra"] = new JsonObject { ["x"] = 1 }));
    }

    [Fact]
    public void Render_RefusesValuesBreakingTheRules()
    {
        var template = ComfyUiWorkflowTemplate.Parse(Fixture(), Policy());
        var policy = Policy();

        Assert.Throws<ComfyUiException>(() => template.Render(Values() with { Width = 1001 }, policy));
        Assert.Throws<ComfyUiException>(() => template.Render(Values() with { Height = 1004 }, policy));
        Assert.Throws<ComfyUiException>(() => template.Render(Values() with { Width = 4096, Height = 4096 }, policy));
        Assert.Throws<ComfyUiException>(() => template.Render(Values() with { Width = 32 }, policy));
        Assert.Throws<ComfyUiException>(() => template.Render(Values() with { Checkpoint = "evil.safetensors" }, policy));
        Assert.Throws<ComfyUiException>(() => template.Render(Values() with { Checkpoint = "../" + Checkpoint }, policy));
        Assert.Throws<ComfyUiException>(() => template.Render(Values() with { Count = 0 }, policy));
        Assert.Throws<ComfyUiException>(() => template.Render(Values() with { Count = 9 }, policy));
        Assert.Throws<ComfyUiException>(() => template.Render(Values() with { Steps = 0 }, policy));
        Assert.Throws<ComfyUiException>(() => template.Render(Values() with { Steps = 1000 }, policy));
        Assert.Throws<ComfyUiException>(() => template.Render(Values() with { Cfg = 100 }, policy));
        Assert.Throws<ComfyUiException>(() => template.Render(Values() with { Cfg = double.NaN }, policy));
        Assert.Throws<ComfyUiException>(() => template.Render(Values() with { Sampler = "euler\"; drop" }, policy));
        Assert.Throws<ComfyUiException>(() => template.Render(Values() with { Seed = -1 }, policy));
        Assert.Throws<ComfyUiException>(() => template.Render(Values() with { Prompt = "  " }, policy));
        Assert.Throws<ComfyUiException>(() => template.Render(Values() with { Prompt = new string('a', 5000) }, policy));
        Assert.Throws<ComfyUiException>(() => template.Render(Values() with { Prompt = "a\0b" }, policy));
    }

    [Fact]
    public void Render_Img2ImgRefusesUnsafeReferenceNamesAndOutOfRangeDenoise()
    {
        var template = ComfyUiWorkflowTemplate.Parse(FixtureFile.ReadText("workflow-img2img.json"), Policy());

        Assert.Throws<ComfyUiException>(() => template.Render(
            Values() with { ReferenceImage = "../reference.png" }, Policy()));
        Assert.Throws<ComfyUiException>(() => template.Render(
            Values() with { ReferenceImage = "reference.png", Denoise = -0.01 }, Policy()));
        Assert.Throws<ComfyUiException>(() => template.Render(
            Values() with { ReferenceImage = "reference.png", Denoise = 1.01 }, Policy()));
        Assert.Throws<ComfyUiException>(() => template.Render(
            Values() with { ReferenceImage = "reference.png", Denoise = double.NaN }, Policy()));
    }

    [Fact]
    public void Render_AcceptsTheLimitValues()
    {
        var template = ComfyUiWorkflowTemplate.Parse(Fixture(), Policy());
        var policy = Policy();

        Assert.NotNull(template.Render(Values() with { Width = 1448, Height = 1448, Count = 4, Steps = 150, Cfg = 30 }, policy));
    }

    [Fact]
    public void Render_RefusesAnEmptyCheckpointAllowlist()
    {
        var template = ComfyUiWorkflowTemplate.Parse(Fixture(), Policy());
        var strict = new ComfyUiHostPolicy();

        Assert.Throws<ComfyUiException>(() => template.Render(Values(), strict));
    }

    [Fact]
    public void AspectRatios_MapToNativeSizes_AndRefuseUnknownRatios()
    {
        var options = new ComfyUiOptions { Width = 832, Height = 1216 };

        Assert.Equal((1344, 768), ComfyUiAspectRatios.Resolve("16:9", options));
        Assert.Equal((768, 1344), ComfyUiAspectRatios.Resolve("9:16", options));
        Assert.Equal((1024, 1024), ComfyUiAspectRatios.Resolve("1:1", options));
        Assert.Equal((832, 1216), ComfyUiAspectRatios.Resolve(null, options));
        Assert.Equal((1152, 896), ComfyUiAspectRatios.Resolve("4:3", options));
        Assert.Throws<ArgumentException>(() => ComfyUiAspectRatios.Resolve("wide", options));
        Assert.Throws<ArgumentException>(() => ComfyUiAspectRatios.Resolve("0:5", options));
    }

    [Fact]
    public void AspectRatios_UnknownRatioUsesTheNearestOneAndSaysSo()
    {
        var options = ComfyUiTestSupport.Options();

        var (size, note) = ComfyUiAspectRatios.ResolveWithNote("21:9", options);

        Assert.Equal((1344, 768), size);
        Assert.Contains("'16:9'", note);
        Assert.Null(ComfyUiAspectRatios.ResolveWithNote("1:1", options).Note);
    }

    [Fact]
    public void AspectRatios_DefaultsStayNearOneMegapixelAndOnTheEightPixelGrid()
    {
        foreach (var (_, (width, height)) in ComfyUiOptions.DefaultAspectRatioSizes)
        {
            Assert.Equal(0, width % 8);
            Assert.Equal(0, height % 8);
            Assert.InRange(width * height, 700_000, 1_100_000);
        }
    }

    [Fact]
    public void AspectRatios_ParseConfiguredSizes()
    {
        var sizes = ComfyUiAspectRatios.Parse("4:3=1152x896, 3:4=896x1152, bad, 1:1=oops");

        Assert.Equal((1152, 896), sizes["4:3"]);
        Assert.Equal((896, 1152), sizes["3:4"]);
        Assert.False(sizes.ContainsKey("1:1"));
        Assert.Equal(ComfyUiOptions.DefaultAspectRatioSizes, ComfyUiAspectRatios.Parse("nothing"));
    }
}
