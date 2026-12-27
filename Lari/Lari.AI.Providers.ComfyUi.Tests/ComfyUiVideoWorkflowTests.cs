using Lari.AI.Providers.ComfyUi.Configuration;
using Lari.AI.Providers.ComfyUi.Exceptions;
using Lari.AI.Providers.ComfyUi.Workflow;
using Xunit;

namespace Lari.AI.Providers.ComfyUi.Tests;

public sealed class ComfyUiVideoWorkflowTests
{
    private const string Template = """
        {
          "1": { "class_type": "CLIPTextEncode", "inputs": { "text": "{{prompt}}" } },
          "2": { "class_type": "LoadImage", "inputs": { "image": "{{reference_image_1}}" } },
          "3": { "class_type": "Wan22ImageToVideoLatent", "inputs": { "start_image": ["2", 0], "width": "{{width}}", "height": "{{height}}", "length": "{{frames}}", "batch_size": 1 } },
          "4": { "class_type": "CreateVideo", "inputs": { "images": ["3", 0], "fps": "{{fps}}" } },
          "5": { "class_type": "SaveVideo", "inputs": { "video": ["4", 0], "filename_prefix": "{{output_prefix}}" } }
        }
        """;

    private static ComfyUiHostPolicy Policy()
    {
        var policy = new ComfyUiHostPolicy();
        policy.AllowClassTypePreset(ComfyUiHostPolicy.WanVideoPreset);
        return policy;
    }

    [Fact]
    public void VideoTemplate_RendersFramesAndFrameRate()
    {
        var policy = Policy();
        var graph = ComfyUiWorkflowTemplate.Parse(Template, policy, video: true).Render(
            new ComfyUiRenderValues("waves", "", 1, 832, 480, "", 1, 20, 5, "uni_pc", ReferenceImage: "ref.png", OutputPrefix: "lari-video/a")
            {
                Frames = 121,
                Fps = 24
            },
            policy);

        Assert.Contains("\"length\":121", graph);
        Assert.Contains("\"fps\":24", graph);
    }

    [Fact]
    public void VideoTemplate_IsRefusedByTheImageParser()
        => Assert.Throws<ComfyUiException>(() => ComfyUiWorkflowTemplate.Parse(Template, Policy()));

    [Fact]
    public void VideoNodes_AreRefusedWithoutThePreset()
        => Assert.Throws<ComfyUiException>(() => ComfyUiWorkflowTemplate.Parse(Template, new ComfyUiHostPolicy(), video: true));
}
