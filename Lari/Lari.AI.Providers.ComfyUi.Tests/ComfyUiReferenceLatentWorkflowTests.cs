using Lari.AI.Providers.ComfyUi.Configuration;
using Lari.AI.Providers.ComfyUi.Exceptions;
using Lari.AI.Providers.ComfyUi.Workflow;
using Lari.AI.Testing.Http;
using Xunit;

namespace Lari.AI.Providers.ComfyUi.Tests;

public sealed class ComfyUiReferenceLatentWorkflowTests
{
    private const string ReferenceGraph = """
        {
        "1":{"class_type":"UNETLoader","inputs":{"unet_name":"flux-2-klein-4b.safetensors","weight_dtype":"default"}},
        "2":{"class_type":"CLIPLoader","inputs":{"clip_name":"qwen_3_4b.safetensors","type":"flux2","device":"default"}},
        "3":{"class_type":"VAELoader","inputs":{"vae_name":"flux2-vae.safetensors"}},
        "4":{"class_type":"CLIPTextEncode","inputs":{"clip":["2",0],"text":"{{prompt}}"}},
        "5":{"class_type":"ConditioningZeroOut","inputs":{"conditioning":["4",0]}},
        "6":{"class_type":"LoadImage","inputs":{"image":"{{reference_image_1}}"}},
        "7":{"class_type":"ImageScaleToTotalPixels","inputs":{"image":["6",0],"upscale_method":"lanczos","megapixels":1.0,"resolution_steps":16}},
        "8":{"class_type":"VAEEncode","inputs":{"pixels":["7",0],"vae":["3",0]}},
        "9":{"class_type":"ReferenceLatent","inputs":{"conditioning":["4",0],"latent":["8",0]}},
        "10":{"class_type":"ReferenceLatent","inputs":{"conditioning":["5",0],"latent":["8",0]}},
        "11":{"class_type":"CFGGuider","inputs":{"model":["1",0],"positive":["9",0],"negative":["10",0],"cfg":1.0}},
        "12":{"class_type":"KSamplerSelect","inputs":{"sampler_name":"euler"}},
        "13":{"class_type":"Flux2Scheduler","inputs":{"steps":4,"width":1280,"height":704}},
        "14":{"class_type":"EmptyFlux2LatentImage","inputs":{"width":1280,"height":704,"batch_size":1}},
        "15":{"class_type":"RandomNoise","inputs":{"noise_seed":"{{seed}}"}},
        "16":{"class_type":"SamplerCustomAdvanced","inputs":{"noise":["15",0],"guider":["11",0],"sampler":["12",0],"sigmas":["13",0],"latent_image":["14",0]}},
        "17":{"class_type":"VAEDecode","inputs":{"samples":["16",0],"vae":["3",0]}},
        "18":{"class_type":"SaveImage","inputs":{"images":["17",0],"filename_prefix":"{{output_prefix}}"}}
        }
        """;

    private const string ZImageGraph = """
        {
        "1":{"class_type":"UNETLoader","inputs":{"unet_name":"z_image_turbo_nvfp4.safetensors","weight_dtype":"default"}},
        "2":{"class_type":"CLIPLoader","inputs":{"clip_name":"qwen_3_4b.safetensors","type":"lumina2"}},
        "3":{"class_type":"VAELoader","inputs":{"vae_name":"ae.safetensors"}},
        "4":{"class_type":"ModelSamplingAuraFlow","inputs":{"model":["1",0],"shift":3.0}},
        "5":{"class_type":"CLIPTextEncode","inputs":{"clip":["2",0],"text":"{{prompt}}"}},
        "6":{"class_type":"ConditioningZeroOut","inputs":{"conditioning":["5",0]}},
        "7":{"class_type":"EmptySD3LatentImage","inputs":{"width":1280,"height":704,"batch_size":1}},
        "8":{"class_type":"KSampler","inputs":{"model":["4",0],"positive":["5",0],"negative":["6",0],"latent_image":["7",0],"seed":"{{seed}}","steps":9,"cfg":1.0,"sampler_name":"res_multistep","scheduler":"simple","denoise":1.0}},
        "9":{"class_type":"VAEDecode","inputs":{"samples":["8",0],"vae":["3",0]}},
        "10":{"class_type":"SaveImage","inputs":{"images":["9",0],"filename_prefix":"{{output_prefix}}"}}
        }
        """;

    private static ComfyUiHostPolicy Policy(string preset)
    {
        var policy = new ComfyUiHostPolicy
        {
            AllowedDiffusionModels = ["flux-2-klein-4b.safetensors", "z_image_turbo_nvfp4.safetensors"],
            AllowedTextEncoders = ["qwen_3_4b.safetensors"],
            AllowedVaes = ["flux2-vae.safetensors", "ae.safetensors"]
        };
        policy.AllowClassTypePreset(preset);
        return policy;
    }

    [Fact]
    public void Parse_AcceptsAReferenceLatentGraphWithoutDenoise()
    {
        var template = ComfyUiWorkflowTemplate.Parse(ReferenceGraph, Policy(ComfyUiHostPolicy.Flux2ReferencePreset));

        Assert.True(template.Uses("reference_image_1"));
        Assert.False(template.Uses("denoise"));
    }

    [Fact]
    public void Parse_AcceptsAZImageGraph()
    {
        var template = ComfyUiWorkflowTemplate.Parse(ZImageGraph, Policy(ComfyUiHostPolicy.ZImagePreset));

        Assert.Contains("ModelSamplingAuraFlow", template.ClassTypes);
    }

    [Fact]
    public void Parse_RefusesAReferenceThatDoesNotReachAReferenceLatent()
    {
        var json = ReferenceGraph.Replace("\"latent\":[\"8\",0]", "\"latent\":[\"14\",0]", StringComparison.Ordinal);

        var exception = Assert.Throws<ComfyUiException>(
            () => ComfyUiWorkflowTemplate.Parse(json, Policy(ComfyUiHostPolicy.Flux2ReferencePreset)));

        Assert.Contains("denoise", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Parse_StillRefusesAnSdxlImg2ImgGraphWithoutDenoise()
    {
        var json = FixtureFile.ReadText("workflow-img2img.json").Replace("\"{{denoise}}\"", "0.5", StringComparison.Ordinal);
        var policy = new ComfyUiHostPolicy { AllowedCheckpoints = ["sd_xl_base_1.0.safetensors"] };

        var exception = Assert.Throws<ComfyUiException>(() => ComfyUiWorkflowTemplate.Parse(json, policy));

        Assert.Contains("denoise", exception.Message, StringComparison.Ordinal);
    }
}
