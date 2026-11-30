using Lari.AI.Core.Billing.Catalog;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Providers.Amazon.Chat;
using Lari.AI.Providers.Amazon.Configuration;
using Lari.AI.Providers.Amazon.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Providers.Amazon.Tests;

/// <summary>
/// The pre-filled Amazon Bedrock defaults agree everywhere they are declared (options, factory fallback, module
/// descriptor, model-options fallback list) and carry a verified price in the bundled catalog. AWS model card for
/// Nova 2 Lite (checked 2026-11-25): model id amazon.nova-2-lite-v1:0, global inference id
/// global.amazon.nova-2-lite-v1:0, Converse, response streaming and client-side tool calling supported, lifecycle Active.
/// Titan Text Embeddings V2 (amazon.titan-embed-text-v2:0) is Active.
/// </summary>
public sealed class BedrockDefaultsTests
{
    private const string ChatDefault = "global.amazon.nova-2-lite-v1:0";
    private const string EmbedDefault = "amazon.titan-embed-text-v2:0";

    [Fact]
    public void OptionsDeclareTheCurrentDefaults()
    {
        var options = new BedrockOptions();

        Assert.Equal(ChatDefault, options.ModelId);
        Assert.Equal(EmbedDefault, options.EmbedModel);
    }

    [Fact]
    public void ChatClientFactoryFallsBackToTheDefaultWhenNoModelIsConfigured()
    {
        var factory = new BedrockChatClientFactory();
        var client = (BedrockChatClient)factory.CreateClient("amazon", new Dictionary<string, string> { ["Region"] = "us-east-1", ["AccessKey"] = "a", ["SecretKey"] = "b" });

        Assert.Equal(ChatDefault, client.Metadata.DefaultModelId);
    }

    [Fact]
    public void ModuleDescriptorDefaultsMatchTheOptions()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddBedrockChatClient();
        var descriptor = services.BuildServiceProvider().GetServices<ModuleDescriptor>().Single(d => d.Name == "amazon");

        Assert.Equal(ChatDefault, descriptor.Parameters.Single(p => p.Name == "ModelId").DefaultValue);
        Assert.Equal(EmbedDefault, descriptor.Parameters.Single(p => p.Name == "EmbedModel").DefaultValue);
    }

    [Fact]
    public void ModelOptionsFallbackListContainsTheChatDefaultWithToolSupport()
    {
        var model = BedrockModelCatalog.Fallback().Single(m => m.Id == ChatDefault);

        Assert.Contains("tools", model.SupportedParameters ?? []);
        Assert.True(BedrockModelRules.For(ChatDefault).IsNova);
    }

    [Theory]
    [InlineData(ChatDefault, 0.30, 2.50)]
    [InlineData("amazon.nova-2-lite-v1:0", 0.33, 2.75)]
    [InlineData(EmbedDefault, 0.02, 0)]
    public void DefaultsHaveAVerifiedCatalogPrice(string modelId, double input, double output)
    {
        var entry = PricingCatalog.Embedded.Find("amazon-bedrock", modelId);

        Assert.NotNull(entry);
        Assert.True(entry!.IsVerified);
        var pricing = PricingCatalog.Embedded.GetModelPricing("amazon-bedrock", modelId);
        Assert.NotNull(pricing);
        Assert.Equal((decimal)input, pricing!.PricePer1MInput);
        Assert.Equal((decimal)output, pricing.PricePer1MOutput);
    }
}
