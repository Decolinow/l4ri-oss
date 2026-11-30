using Lari.AI.Core.Generation.Domain;
using Lari.AI.Core.Generation.Ports;
using Xunit;

namespace Lari.AI.Core.Tests.Generation;

public sealed class VoiceDesignContractTests
{
    [Fact]
    public async Task AFakeClientReturnsPreviewsAndCreatesTheChosenVoice()
    {
        IVoiceDesignClient client = new FakeVoiceDesignClient();

        var design = await client.DesignAsync(
            new VoiceDesignRequest("a calm narrator", AutoGenerateText: true),
            TestContext.Current.CancellationToken);

        Assert.Equal(2, design.Previews.Count);
        Assert.NotEqual(design.Previews[0].GeneratedVoiceId, design.Previews[1].GeneratedVoiceId);

        var created = await client.CreateVoiceAsync(
            new VoiceCreationRequest("Narrator", "a calm narrator", design.Previews[0].GeneratedVoiceId),
            TestContext.Current.CancellationToken);

        Assert.False(string.IsNullOrWhiteSpace(created.ExternalVoiceId));
        Assert.Equal("fake", created.ProviderName);
    }

    private sealed class FakeVoiceDesignClient : IVoiceDesignClient
    {
        public Task<VoiceDesignResult> DesignAsync(
            VoiceDesignRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(new VoiceDesignResult(
                [
                    new VoiceDesignPreview("gen-1", [1], "audio/mpeg", 2.5, "en"),
                    new VoiceDesignPreview("gen-2", [2], "audio/mpeg", 2.5, "en")
                ],
                "preview text",
                "fake"));

        public Task<VoiceCreationResult> CreateVoiceAsync(
            VoiceCreationRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(new VoiceCreationResult("voice-" + request.GeneratedVoiceId, request.Name, null, "fake"));
    }
}
