using Lari.AI.Channels.Ports;
using Lari.AI.Channels.WhatsApp.Application;
using Lari.AI.Channels.WhatsApp.Configuration;
using Lari.AI.Channels.WhatsApp.Contracts;
using Lari.AI.Channels.WhatsApp.Infrastructure;
using Lari.AI.Channels.WhatsApp.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace Lari.AI.Channels.WhatsApp.Tests.DependencyInjection;

public sealed class WhatsAppServiceExtensionsTests
{
    [Fact]
    public void AddWhatsApp_RegistersSelfRegisteredModuleDescriptor()
    {
        var provider = BuildProvider();

        var descriptor = Assert.Single(
            provider.GetServices<ModuleDescriptor>(),
            d => d.Name == "whatsapp");

        Assert.Equal(ModuleCategory.Channels, descriptor.Category);
        Assert.Equal("WhatsApp", descriptor.DisplayName);
        Assert.Contains(descriptor.Parameters, p => p.Name == "AppSecret" && p.IsSecret);
        Assert.Contains(descriptor.Parameters, p => p.Name == "AccessToken" && p.IsSecret);
        Assert.Contains(descriptor.Parameters, p => p.Name == "PhoneNumberId");
    }

    [Fact]
    public void AddWhatsApp_RegistersPortImplementations()
    {
        var provider = BuildProvider();

        Assert.IsType<InMemoryWhatsAppWebhookInbox>(
            provider.GetRequiredService<IWhatsAppWebhookInbox>());
        Assert.IsType<WhatsAppInboundNormalizer>(
            provider.GetRequiredService<IChannelInboundNormalizer>());
        Assert.IsType<WhatsAppChannelOutboundSender>(
            provider.GetRequiredService<IChannelOutboundSender>());
        Assert.IsType<InMemoryHumanHandoffService>(
            provider.GetRequiredService<IHumanHandoffService>());
    }

    [Theory]
    [InlineData("GraphApiVersion", "v23.0", true)]
    [InlineData("GraphApiVersion", "23.0", true)]
    [InlineData("GraphApiVersion", "v30.2", true)]
    [InlineData("GraphApiVersion", "latest", false)]
    [InlineData("DefaultTemplateLanguage", "en_US", true)]
    [InlineData("DefaultTemplateLanguage", "english", false)]
    [InlineData("StoreMode", "blob", true)]
    [InlineData("StoreMode", "mongodb", false)]
    public void AddWhatsApp_DeclaresChoicesAndFormatsForConstrainedParameters(string name, string value, bool valid)
    {
        var descriptor = Assert.Single(BuildProvider().GetServices<ModuleDescriptor>(), d => d.Name == "whatsapp");
        var parameter = Assert.Single(descriptor.Parameters, p => p.Name == name);

        Assert.Equal(ModuleParameterType.Enum, parameter.Type);
        Assert.NotEmpty(parameter.AllowedValues!);
        Assert.Null(ModuleParameterTypes.Validate(parameter, parameter.DefaultValue));
        Assert.Equal(valid, ModuleParameterTypes.Validate(parameter, value) is null);
    }

    [Fact]
    public void AddWhatsApp_RegistersGraphApiClient()
    {
        var provider = BuildProvider();

        Assert.NotNull(provider.GetRequiredService<WhatsAppCloudApiClient>());
        Assert.NotNull(provider.GetRequiredService<IHttpClientFactory>());
    }

    [Fact]
    public void AddWhatsApp_RegistersMediaDownloader()
    {
        var provider = BuildProvider();

        // Note: WhatsAppMediaDownloader depends on IStorageUsageResolver which is
        // registered by AddLariStorageLocal (called in Program.cs before AddWhatsApp).
        // This test only verifies the downloader is registered.
        Assert.NotNull(provider.GetService<WhatsAppMediaDownloader>());
    }

    [Fact]
    public async Task AddWhatsApp_WithoutAStorageResolver_StillBuildsTheWorkerAndKeepsAttachmentsAsReceived()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Modules:whatsapp:AppSecret"] = "test-app-secret",
                ["Modules:whatsapp:VerifyToken"] = "test-verify-token",
                ["Modules:whatsapp:AccessToken"] = "test-access-token",
                ["Modules:whatsapp:PhoneNumberId"] = "1234",
            })
            .Build();
        // No AddLariStorage*: nothing registers IStorageUsageResolver.
        await using var provider = new ServiceCollection()
            .AddLogging()
            .AddSingleton<IConfiguration>(configuration)
            .AddSingleton<IModuleRegistry, FakeModuleRegistry>()
            .AddSingleton<IModuleEnablementStore, FakeModuleEnablementStore>()
            .AddSingleton<Lari.AI.Core.Agents.Ports.IAgentRuntime>(
                _ => new Application.Fakes.FakeAgentRuntime((_, __) => Application.Fakes.FakeAgentRuntime.Output("test")))
            .AddWhatsApp(configuration)
            .BuildServiceProvider();

        Assert.NotNull(provider.GetRequiredService<WhatsAppInboxWorker>());
        var downloader = provider.GetRequiredService<WhatsAppMediaDownloader>();
        using var metadata = System.Text.Json.JsonDocument.Parse("{}");
        var message = new Lari.AI.Channels.Domain.InboundChannelMessage(
            "tenant-1",
            "whatsapp",
            "1234",
            "5511999990000",
            "msg-1",
            "5511999990000",
            null,
            Lari.AI.Channels.Domain.ChannelMessageType.Image,
            null,
            DateTimeOffset.UtcNow,
            null,
            [new Lari.AI.Channels.Domain.ChannelAttachment("media-1", Lari.AI.Channels.Domain.ChannelMessageType.Image, "image/png", "pic.png")],
            metadata);

        var resolved = await downloader.ResolveAttachmentsAsync(message, "tenant-1", TestContext.Current.CancellationToken);

        var attachment = Assert.Single(resolved);
        Assert.Equal("media-1", attachment.Id);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AddWhatsApp_KeepsTheStorageResolverTheHostRegistered(bool registeredBeforeAddWhatsApp)
    {
        var configuration = new ConfigurationBuilder().Build();
        var hostResolver = new HostStorageResolver();
        var services = new ServiceCollection().AddLogging().AddSingleton<IConfiguration>(configuration);
        if (registeredBeforeAddWhatsApp)
        {
            services.AddSingleton<Lari.AI.Storage.Application.IStorageUsageResolver>(hostResolver);
        }

        services.AddWhatsApp(configuration);
        if (!registeredBeforeAddWhatsApp)
        {
            services.AddSingleton<Lari.AI.Storage.Application.IStorageUsageResolver>(hostResolver);
        }

        using var provider = services.BuildServiceProvider();

        Assert.Same(hostResolver, provider.GetRequiredService<Lari.AI.Storage.Application.IStorageUsageResolver>());
    }

    [Fact]
    public void AddWhatsApp_BindsModuleConfigIntoOptions()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Modules:whatsapp:GraphApiVersion"] = "v99.0",
                ["Modules:whatsapp:VerifyToken"] = "verify-from-config",
                ["Modules:whatsapp:AppSecret"] = "secret-from-config",
                ["Modules:whatsapp:AccessToken"] = "token-from-config",
                ["Modules:whatsapp:PhoneNumberId"] = "555",
            })
            .Build();

        var provider = new ServiceCollection()
            .AddLogging()
            .AddSingleton<IConfiguration>(configuration)
            .AddWhatsApp(configuration)
            .BuildServiceProvider();

        var options = provider.GetRequiredService<IOptions<WhatsAppOptions>>().Value;
        Assert.Equal("v99.0", options.GraphApiVersion);
        Assert.Equal("verify-from-config", options.VerifyToken);
        Assert.Equal("secret-from-config", options.AppSecret);
        Assert.Equal("token-from-config", options.AccessToken);
        Assert.Equal("555", options.PhoneNumberId);
    }

    [Fact]
    public void AddWhatsApp_BindsEnvironmentVariablesAsFallback()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["WHATSAPP_VERIFY_TOKEN"] = "verify-from-env",
                ["WHATSAPP_APP_SECRET"] = "secret-from-env",
                ["WHATSAPP_ACCESS_TOKEN"] = "token-from-env",
                ["WHATSAPP_PHONE_NUMBER_ID"] = "777",
            })
            .Build();

        var provider = new ServiceCollection()
            .AddLogging()
            .AddSingleton<IConfiguration>(configuration)
            .AddWhatsApp(configuration)
            .BuildServiceProvider();

        var options = provider.GetRequiredService<IOptions<WhatsAppOptions>>().Value;
        Assert.Equal("verify-from-env", options.VerifyToken);
        Assert.Equal("secret-from-env", options.AppSecret);
        Assert.Equal("token-from-env", options.AccessToken);
        Assert.Equal("777", options.PhoneNumberId);
    }

    [Fact]
    public void AddWhatsApp_BindsHandoffCommandsFromConfig()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Modules:whatsapp:HandoffCommands"] = "humano,operador",
            })
            .Build();

        var provider = new ServiceCollection()
            .AddLogging()
            .AddSingleton<IConfiguration>(configuration)
            .AddWhatsApp(configuration)
            .BuildServiceProvider();

        var options = provider.GetRequiredService<IOptions<WhatsAppOptions>>().Value;
        Assert.Equal(new[] { "humano", "operador" }, options.HandoffCommands);
    }

    private static ServiceProvider BuildProvider()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Modules:whatsapp:AppSecret"] = "test-app-secret",
                ["Modules:whatsapp:VerifyToken"] = "test-verify-token",
                ["Modules:whatsapp:AccessToken"] = "test-access-token",
                ["Modules:whatsapp:PhoneNumberId"] = "1234",
            })
            .Build();

        return new ServiceCollection()
            .AddLogging()
            .AddSingleton<IConfiguration>(configuration)
            .AddSingleton<IModuleRegistry, FakeModuleRegistry>()
            .AddSingleton<IModuleEnablementStore, FakeModuleEnablementStore>()
            .AddLariStorageLocal(configuration)
            .AddWhatsApp(configuration)
            .BuildServiceProvider();
    }

    private sealed class HostStorageResolver : Lari.AI.Storage.Application.IStorageUsageResolver
    {
        public Task<Lari.AI.Storage.Ports.IObjectStorage> ResolveAsync(string usage, string tenantId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    private sealed class FakeModuleRegistry : IModuleRegistry
    {
        public IReadOnlyList<ModuleDescriptor> ListRegistered() => [];
    }

    private sealed class FakeModuleEnablementStore : IModuleEnablementStore
    {
        public ValueTask<ModuleEnablementRecord> GetAsync(string tenantId, string moduleName, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(new ModuleEnablementRecord(tenantId, moduleName, true, DateTimeOffset.UtcNow, "test"));

        public ValueTask<IReadOnlyList<ModuleEnablementRecord>> ListAsync(string tenantId, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IReadOnlyList<ModuleEnablementRecord>>([]);

        public ValueTask UpsertAsync(ModuleEnablementRecord record, CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;
    }
}
