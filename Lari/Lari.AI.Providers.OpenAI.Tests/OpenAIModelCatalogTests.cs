using System.Text;
using Lari.AI.Providers.OpenAI.Models;
using Xunit;

namespace Lari.AI.Providers.OpenAI.Tests;

public sealed class OpenAIModelCatalogTests
{
    [Theory]
    [InlineData("text-embedding-3-small", "embedding")]
    [InlineData("gpt-image-1", "image")]
    [InlineData("dall-e-3", "image")]
    [InlineData("sora-2", "video")]
    [InlineData("whisper-1", "transcription")]
    [InlineData("gpt-4o-transcribe", "transcription")]
    [InlineData("gpt-4o-mini-tts", "speech")]
    [InlineData("gpt-4o-mini", "chat")]
    [InlineData("o3", "chat")]
    [InlineData("my-gateway-model", "other")]
    public void ClassifiesAModelIdByItsFamily(string id, string kind)
        => Assert.Equal(kind, OpenAIModelKinds.Classify(id));

    [Fact]
    public void ParseFiltersByTheAskedKindAndByDefaultKeepsTheModuleKinds()
    {
        var json = Encoding.UTF8.GetBytes("""{"data":[{"id":"gpt-image-1"},{"id":"sora-2"},{"id":"gpt-4o"},{"id":"tts-1"}]}""");

        var images = OpenAIModelList.Parse(json, "image", ["image", "video"]);
        var defaults = OpenAIModelList.Parse(json, null, ["image", "video"]);

        Assert.Equal(["gpt-image-1"], images.Select(model => model.Id));
        Assert.Equal(["gpt-image-1", "sora-2"], defaults.Select(model => model.Id).Order());
        Assert.All(defaults, model => Assert.Contains(model.Kind, new[] { "image", "video" }));
    }

    [Fact]
    public void ParseOfAnUnexpectedShapeIsEmpty()
        => Assert.Empty(OpenAIModelList.Parse(Encoding.UTF8.GetBytes("""{"foo":1}"""), null, ["image"]));
}
