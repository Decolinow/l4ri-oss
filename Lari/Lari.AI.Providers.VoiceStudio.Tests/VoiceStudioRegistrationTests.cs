using Lari.AI.Core.Generation.Domain;
using Lari.AI.Core.Generation.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Providers.VoiceStudio.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Providers.VoiceStudio.Tests;

public sealed class VoiceStudioRegistrationTests
{
    private static ServiceProvider Build()
    {
        var services = new ServiceCollection();
        services.Configure<VoiceStudioHostPolicy>(policy =>
        {
            policy.AllowedBaseHosts = ["localhost", "voices.example.test"];
            policy.AllowInsecureLoopback = true;
        });
        services.AddVoiceStudio();
        return services.BuildServiceProvider();
    }

    [Fact]
    public void AddVoiceStudio_RegistersTheModuleDescriptor()
    {
        using var provider = Build();

        var descriptor = Assert.Single(provider.GetServices<ModuleDescriptor>());
        Assert.Equal("voicestudio-media", descriptor.Name);
        Assert.Equal(ModuleCategory.ModelProvider, descriptor.Category);
        var names = descriptor.Parameters.Select(p => p.Name).ToArray();
        Assert.Equal(
            ["BaseUrl", "ApiKey", "ModelId", "OutputFormat", "TimeoutSeconds", "MaxTextCharacters", "MaxRequestBytes", "MaxResponseBytes"],
            names);
        Assert.True(descriptor.Parameters.Single(p => p.Name == "ApiKey").IsSecret);
        Assert.Equal("http://localhost:3900", descriptor.Parameters.Single(p => p.Name == "BaseUrl").DefaultValue);
    }

    [Fact]
    public void AddVoiceStudio_RegistersBothFactoriesForTheModule()
    {
        using var provider = Build();

        var speech = Assert.Single(provider.GetServices<ISpeechSynthesisClientFactory>());
        var cloning = Assert.Single(provider.GetServices<IVoiceCloningClientFactory>());
        Assert.Equal("voicestudio-media", speech.ModuleName);
        Assert.Equal("voicestudio-media", cloning.ModuleName);
    }

    [Fact]
    public void AddVoiceStudio_RegistersTheNamedHttpClientWithAnInfiniteTimeout()
    {
        using var provider = Build();

        var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient("lari-voicestudio-media");

        Assert.Equal(Timeout.InfiniteTimeSpan, client.Timeout);
    }

    [Fact]
    public void TheFactories_BuildClientsFromTheConfigAndRejectAnInvalidConfig()
    {
        using var provider = Build();
        var speech = provider.GetRequiredService<ISpeechSynthesisClientFactory>();
        var cloning = provider.GetRequiredService<IVoiceCloningClientFactory>();

        Assert.NotNull(speech.CreateClient("voicestudio-media", new Dictionary<string, string>()));
        Assert.NotNull(cloning.CreateClient("voicestudio-media", new Dictionary<string, string> { ["BaseUrl"] = "https://voices.example.test" }));
        var bad = new Dictionary<string, string> { ["BaseUrl"] = "http://voices.example.test" };
        Assert.Throws<ArgumentException>(() => speech.CreateClient("voicestudio-media", bad));
        Assert.Throws<ArgumentException>(() => cloning.CreateClient("voicestudio-media", bad));
    }

    [Fact]
    public async Task ACreatedSpeechClient_ValidatesBeforeUsingTheNetwork()
    {
        using var provider = Build();
        var client = provider.GetRequiredService<ISpeechSynthesisClientFactory>()
            .CreateClient("voicestudio-media", new Dictionary<string, string> { ["MaxTextCharacters"] = "3" });

        await Assert.ThrowsAsync<ArgumentException>(() => client.SynthesizeAsync(new SpeechSynthesisRequest("toolong", "v")));
    }
}
