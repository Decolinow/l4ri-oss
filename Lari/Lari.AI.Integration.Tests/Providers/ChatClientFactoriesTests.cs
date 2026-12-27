using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Providers.Amazon.Chat;
using Lari.AI.Providers.Amazon.Configuration;
using Lari.AI.Providers.Amazon.Embeddings;
using Lari.AI.Providers.Google.Chat;
using Lari.AI.Providers.Google.Configuration;
using Lari.AI.Providers.Google.Embeddings;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace Lari.AI.Integration.Tests.Providers;

/// <summary>
/// Contract tests for factory and DI registration:
/// verifies that <see cref="BedrockChatClientFactory"/> and
/// <see cref="VertexAIChatClientFactory"/> correctly parse configuration
/// dictionaries and create clients, and that the DI extensions register
/// all required services including validators and keyed singletons.
/// </summary>
public sealed class ChatClientFactoriesTests
{
    // ---- Bedrock factory ----

    [Fact]
    public void BedrockChatClientFactory_CreateClient_ParsesConfigurationAndCreatesClient()
    {
        var factory = new BedrockChatClientFactory();
        var config = new Dictionary<string, string>
        {
            ["Region"] = "us-west-2",
            ["ModelId"] = "amazon.nova-pro-v1",
            ["AccessKey"] = "AKIAIOSFODNN7EXAMPLE",
            ["SecretKey"] = "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY",
            ["SessionToken"] = "session-token",
            ["ProfileName"] = "test-profile",
            ["MaxRetries"] = "5",
            ["Timeout"] = "00:00:30",
            ["EndpointOverride"] = "https://custom-endpoint.amazonaws.com",
            ["GuardrailId"] = "gr-123",
            ["GuardrailVersion"] = "1"
        };

        var client = factory.CreateClient("amazon", config);

        Assert.NotNull(client);
        Assert.IsType<BedrockChatClient>(client);
        Assert.Equal("amazon", factory.ModuleName);
    }

    [Fact]
    public void BedrockChatClientFactory_CreateClient_UsesDefaultsWhenKeysMissing()
    {
        var factory = new BedrockChatClientFactory(Options.Create(new BedrockHostPolicy { AllowHostCredentials = true }));
        var config = new Dictionary<string, string>();

        var client = factory.CreateClient("amazon", config);

        Assert.NotNull(client);
        Assert.IsType<BedrockChatClient>(client);
    }

    // ---- Vertex AI factory ----

    [Fact]
    public void VertexAIChatClientFactory_ModuleName_IsGoogle()
    {
        var factory = new VertexAIChatClientFactory();
        Assert.Equal("google", factory.ModuleName);
    }

    [Fact]
    public void VertexAIChatClientFactory_CreateClient_ThrowsWhenProjectIdMissing()
    {
        var factory = new VertexAIChatClientFactory();
        var config = new Dictionary<string, string>();

        var error = Assert.Throws<Lari.AI.Core.Shared.Errors.LariException>(() => factory.CreateClient("google", config));
        Assert.Equal(Lari.AI.Core.Shared.Errors.LariErrorCategory.InvalidRequest, error.Category);
        Assert.Contains("ProjectId", error.Message);
        Assert.Throws<Lari.AI.Core.Shared.Errors.LariException>(
            () => factory.CreateClient("google", new Dictionary<string, string> { ["ProjectId"] = "  " }));
    }

    // ---- Endpoint policy ----

    [Theory]
    [InlineData("http://169.254.169.254")]
    [InlineData("https://evil.example")]
    [InlineData("https://127.0.0.1")]
    public void BedrockChatClientFactory_CreateClient_RejectsAnEndpointOutsideTheDefaultHosts(string endpoint)
    {
        var factory = new BedrockChatClientFactory();

        Assert.Throws<ArgumentException>(() => factory.CreateClient("amazon", new Dictionary<string, string> { ["EndpointOverride"] = endpoint }));
    }

    [Fact]
    public void BedrockChatClientFactory_CreateClient_AcceptsAnAwsEndpointAndAnOperatorListedHost()
    {
        var aws = new BedrockChatClientFactory(Options.Create(new BedrockHostPolicy { AllowHostCredentials = true }));
        var gateway = new BedrockChatClientFactory(Options.Create(new BedrockHostPolicy { AllowHostCredentials = true, AllowedEndpointHosts = ["gateway.example.com"] }));

        Assert.IsType<BedrockChatClient>(aws.CreateClient(
            "amazon", new Dictionary<string, string> { ["EndpointOverride"] = "https://bedrock-runtime.us-east-1.amazonaws.com" }));
        Assert.IsType<BedrockChatClient>(gateway.CreateClient(
            "amazon", new Dictionary<string, string> { ["EndpointOverride"] = "https://gateway.example.com" }));
    }

    [Theory]
    [InlineData("evil.example:443")]
    [InlineData("http://us-central1-aiplatform.googleapis.com")]
    [InlineData("169.254.169.254")]
    public void VertexAIChatClientFactory_CreateClient_RejectsAnApiEndpointOutsideTheDefaultHosts(string apiEndpoint)
    {
        var factory = new VertexAIChatClientFactory();

        Assert.Throws<ArgumentException>(() => factory.CreateClient(
            "google", new Dictionary<string, string> { ["ProjectId"] = "project", ["ApiEndpoint"] = apiEndpoint }));
    }

    [Theory]
    [InlineData("us-central1-aiplatform.googleapis.com")]
    [InlineData("https://aiplatform.googleapis.com")]
    public void VertexAIChatClientFactory_CreateClient_AcceptsGoogleEndpointsWithoutRejectingThem(string apiEndpoint)
    {
        var options = new VertexAIOptions { ProjectId = "project", ApiEndpoint = apiEndpoint };

        VertexAIEndpointPolicy.Validate(options, new GoogleVertexHostPolicy());
        VertexAIEndpointPolicy.Validate(new VertexAIOptions { ProjectId = "project", Location = "europe-west4" }, null);
    }

    // ---- Bedrock validators ----

    [Fact]
    public void BedrockOptionsValidator_WhenValid_ReturnsSuccess()
    {
        var validator = new BedrockOptionsValidator();
        var options = new BedrockOptions
        {
            Region = "us-east-1",
            ModelId = "amazon.titan-text-express-v1"
        };

        var result = validator.Validate(null, options);

        Assert.True(result.Succeeded);
    }

    [Fact]
    public void BedrockOptionsValidator_WhenRegionMissing_ReturnsFailure()
    {
        var validator = new BedrockOptionsValidator();
        var options = new BedrockOptions
        {
            Region = "",
            ModelId = "amazon.titan-text-express-v1"
        };

        var result = validator.Validate(null, options);

        Assert.False(result.Succeeded);
        Assert.Contains("Region", result.FailureMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void BedrockOptionsValidator_WhenModelIdMissing_ReturnsFailure()
    {
        var validator = new BedrockOptionsValidator();
        var options = new BedrockOptions
        {
            Region = "us-east-1",
            ModelId = ""
        };

        var result = validator.Validate(null, options);

        Assert.False(result.Succeeded);
        Assert.Contains("ModelId", result.FailureMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void BedrockOptionsValidator_WhenSessionTokenHasNoKeys_ReturnsFailure()
    {
        var validator = new BedrockOptionsValidator();
        var options = new BedrockOptions
        {
            Region = "us-east-1",
            ModelId = "amazon.titan-text-express-v1",
            SessionToken = "session-token"
        };

        var result = validator.Validate(null, options);

        Assert.False(result.Succeeded);
        Assert.Contains("SessionToken", result.FailureMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void BedrockChatClientFactory_CreateClient_WithSessionTokenAndKeys_DoesNotThrow()
    {
        var factory = new BedrockChatClientFactory();
        var config = new Dictionary<string, string>
        {
            ["AccessKey"] = "AKIAIOSFODNN7EXAMPLE",
            ["SecretKey"] = "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY",
            ["SessionToken"] = "session-token"
        };

        Assert.IsType<BedrockChatClient>(factory.CreateClient("amazon", config));
    }

    // ---- Vertex AI validators ----

    [Fact]
    public void VertexAIOptionsValidator_WhenValid_ReturnsSuccess()
    {
        var validator = new VertexAIOptionsValidator();
        var options = new VertexAIOptions
        {
            ProjectId = "my-project",
            Location = "us-central1",
            ModelId = "gemini-1.5-pro"
        };

        var result = validator.Validate(null, options);

        Assert.True(result.Succeeded);
    }

    [Fact]
    public void VertexAIOptionsValidator_WhenProjectIdMissing_ReturnsFailure()
    {
        var validator = new VertexAIOptionsValidator();
        var options = new VertexAIOptions
        {
            ProjectId = "",
            Location = "us-central1",
            ModelId = "gemini-1.5-pro"
        };

        var result = validator.Validate(null, options);

        Assert.False(result.Succeeded);
        Assert.Contains("ProjectId", result.FailureMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void VertexAIOptionsValidator_WhenLocationMissing_ReturnsFailure()
    {
        var validator = new VertexAIOptionsValidator();
        var options = new VertexAIOptions
        {
            ProjectId = "my-project",
            Location = "",
            ModelId = "gemini-1.5-pro"
        };

        var result = validator.Validate(null, options);

        Assert.False(result.Succeeded);
        Assert.Contains("Location", result.FailureMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void VertexAIOptionsValidator_WhenModelIdAndModelPathMissing_ReturnsFailure()
    {
        var validator = new VertexAIOptionsValidator();
        var options = new VertexAIOptions
        {
            ProjectId = "my-project",
            Location = "us-central1",
            ModelId = "",
            ModelPath = null
        };

        var result = validator.Validate(null, options);

        Assert.False(result.Succeeded);
        Assert.Contains("ModelId", result.FailureMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void VertexAIOptionsValidator_WhenModelPathSet_ReturnsSuccess()
    {
        var validator = new VertexAIOptionsValidator();
        var options = new VertexAIOptions
        {
            ProjectId = "my-project",
            Location = "us-central1",
            ModelPath = "projects/p/locations/l/models/m"
        };

        var result = validator.Validate(null, options);

        Assert.True(result.Succeeded);
    }

    [Fact]
    public void VertexAIOptionsValidator_WhenSafetySettingsInvalid_ReturnsFailure()
    {
        var validator = new VertexAIOptionsValidator();
        var options = new VertexAIOptions
        {
            ProjectId = "my-project",
            Location = "us-central1",
            ModelId = "gemini-1.5-pro",
            SafetySettings =
            [
                new SafetySettingDescriptor { Category = "InvalidCategory", Threshold = "BlockOnlyHigh" }
            ]
        };

        var result = validator.Validate(null, options);

        Assert.False(result.Succeeded);
        Assert.Contains("InvalidCategory", result.FailureMessage);
    }

    // ---- Bedrock DI registration ----

    [Fact]
    public void AddBedrockChatClient_RegistersAllRequiredServices()
    {
        var services = new ServiceCollection();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Modules:amazon:Region"] = "us-east-1",
                ["Modules:amazon:ModelId"] = "amazon.titan-text-express-v1"
            })
            .Build();
        services.AddSingleton<IConfiguration>(configuration);

        services.AddBedrockChatClient();

        var provider = services.BuildServiceProvider();

        // Options
        var options = provider.GetRequiredService<IOptions<BedrockOptions>>().Value;
        Assert.Equal("us-east-1", options.Region);
        Assert.Equal("amazon.titan-text-express-v1", options.ModelId);

        // Validator
        var validator = provider.GetRequiredService<IValidateOptions<BedrockOptions>>();
        Assert.IsType<BedrockOptionsValidator>(validator);

        // Chat client
        var chatClient = provider.GetRequiredService<BedrockChatClient>();
        Assert.NotNull(chatClient);

        // Keyed chat client
        var keyedClient = provider.GetRequiredKeyedService<IChatClient>("amazon");
        Assert.NotNull(keyedClient);
        Assert.Same(chatClient, keyedClient);

        // Model provider
        var modelProvider = provider.GetRequiredService<ILariModelProvider>();
        Assert.NotNull(modelProvider);
        Assert.Same(chatClient, modelProvider);

        // Embedding generator
        var embeddingGenerator = provider.GetRequiredKeyedService<IEmbeddingGenerator<string, Embedding<float>>>("amazon");
        Assert.NotNull(embeddingGenerator);
        Assert.IsType<BedrockEmbeddingGenerator>(embeddingGenerator);

        // Module descriptor
        var moduleDescriptor = provider.GetRequiredService<ModuleDescriptor>();
        Assert.Equal("amazon", moduleDescriptor.Name);
        Assert.Equal(ModuleCategory.ModelProvider, moduleDescriptor.Category);

        // Factories
        var chatFactory = provider.GetRequiredService<IChatClientFactory>();
        Assert.IsType<BedrockChatClientFactory>(chatFactory);

        var embeddingFactory = provider.GetRequiredService<IEmbeddingGeneratorFactory>();
        Assert.IsType<BedrockEmbeddingGeneratorFactory>(embeddingFactory);
    }

    [Fact]
    public void AddBedrockChatClient_WithConfigureAction_AppliesConfiguration()
    {
        var services = new ServiceCollection();
        var configuration = new ConfigurationBuilder().Build();
        services.AddSingleton<IConfiguration>(configuration);

        services.AddBedrockChatClient(options =>
        {
            options.Region = "eu-west-1";
            options.ModelId = "amazon.nova-pro-v1";
        });

        var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<BedrockOptions>>().Value;

        Assert.Equal("eu-west-1", options.Region);
        Assert.Equal("amazon.nova-pro-v1", options.ModelId);
    }

    // ---- Vertex AI DI registration ----

    [Fact]
    public void AddVertexAIChatClient_RegistersOptionsAndValidators()
    {
        var services = new ServiceCollection();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Modules:google:ProjectId"] = "my-project",
                ["Modules:google:Location"] = "us-central1",
                ["Modules:google:ModelId"] = "gemini-1.5-pro"
            })
            .Build();
        services.AddSingleton<IConfiguration>(configuration);

        services.AddVertexAIChatClient();

        var provider = services.BuildServiceProvider();

        // Options
        var options = provider.GetRequiredService<IOptions<VertexAIOptions>>().Value;
        Assert.Equal("my-project", options.ProjectId);
        Assert.Equal("us-central1", options.Location);
        Assert.Equal("gemini-1.5-pro", options.ModelId);

        // Validator
        var validator = provider.GetRequiredService<IValidateOptions<VertexAIOptions>>();
        Assert.IsType<VertexAIOptionsValidator>(validator);

        // Module descriptor
        var moduleDescriptor = provider.GetRequiredService<ModuleDescriptor>();
        Assert.Equal("google", moduleDescriptor.Name);
        Assert.Equal(ModuleCategory.ModelProvider, moduleDescriptor.Category);

        // Factories
        var chatFactory = provider.GetRequiredService<IChatClientFactory>();
        Assert.IsType<VertexAIChatClientFactory>(chatFactory);

        var embeddingFactory = provider.GetRequiredService<IEmbeddingGeneratorFactory>();
        Assert.IsType<VertexAIEmbeddingGeneratorFactory>(embeddingFactory);
    }

    [Fact]
    public void AddVertexAIChatClient_WithConfigureAction_AppliesConfiguration()
    {
        var services = new ServiceCollection();
        var configuration = new ConfigurationBuilder().Build();
        services.AddSingleton<IConfiguration>(configuration);

        services.AddVertexAIChatClient(options =>
        {
            options.ProjectId = "custom-project";
            options.Location = "europe-west4";
            options.ModelId = "gemini-2.0-flash";
        });

        var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<VertexAIOptions>>().Value;

        Assert.Equal("custom-project", options.ProjectId);
        Assert.Equal("europe-west4", options.Location);
        Assert.Equal("gemini-2.0-flash", options.ModelId);
    }

    [Fact]
    public void AddVertexAIChatClient_ReadsLegacyEnvironmentVariables()
    {
        var services = new ServiceCollection();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["GOOGLE_PROJECT_ID"] = "legacy-project",
                ["GOOGLE_LOCATION"] = "asia-east1",
                ["GOOGLE_MODEL_ID"] = "gemini-pro"
            })
            .Build();
        services.AddSingleton<IConfiguration>(configuration);

        services.AddVertexAIChatClient();

        var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<VertexAIOptions>>().Value;

        Assert.Equal("legacy-project", options.ProjectId);
        Assert.Equal("asia-east1", options.Location);
        Assert.Equal("gemini-pro", options.ModelId);
    }

    [Fact]
    public void AddVertexAIChatClient_ParsesSafetySettingsFromConfig()
    {
        var services = new ServiceCollection();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Modules:google:ProjectId"] = "my-project",
                ["Modules:google:Location"] = "us-central1",
                ["Modules:google:ModelId"] = "gemini-1.5-pro",
                ["Modules:google:SafetySettings"] = "DangerousContent=BlockOnlyHigh;Harassment=BlockMediumAndAbove"
            })
            .Build();
        services.AddSingleton<IConfiguration>(configuration);

        services.AddVertexAIChatClient();

        var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<VertexAIOptions>>().Value;

        Assert.Equal(2, options.SafetySettings.Count);
        Assert.Equal("DangerousContent", options.SafetySettings[0].Category);
        Assert.Equal("BlockOnlyHigh", options.SafetySettings[0].Threshold);
        Assert.Equal("Harassment", options.SafetySettings[1].Category);
        Assert.Equal("BlockMediumAndAbove", options.SafetySettings[1].Threshold);
    }
}
