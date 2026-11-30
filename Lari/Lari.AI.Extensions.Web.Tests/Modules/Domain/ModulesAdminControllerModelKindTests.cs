using System.Collections;
using System.Reflection;
using System.Security.Claims;
using Lari.AI.Api.Controllers;
using Lari.AI.Core.Billing.Catalog;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Providers.Domain;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Runtime.Modules.Infrastructure.InMemory;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Modules.Domain;

/// <summary>
/// <c>GET /api/admin/modules/{name}/model-options?kind=</c>: one kind of model from a provider that offers several, and the
/// model list of a media module that can read its provider's models.
/// </summary>
public sealed class ModulesAdminControllerModelKindTests
{
    private static object? Get(object obj, string name)
        => obj.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance)?.GetValue(obj);

    private static List<string?> Ids(object body)
        => ((IEnumerable)Get(body, "models")!).Cast<object>().Select(model => (string?)Get(model, "id")).ToList();

    private static async Task<ModulesAdminController> CreateAsync(
        IServiceProvider services, ModuleDescriptor module, bool enabled = true, IDictionary<string, string?>? host = null)
    {
        var enablement = new InMemoryModuleEnablementStore();
        await enablement.UpsertAsync(new ModuleEnablementRecord("default", module.Name, enabled, DateTimeOffset.UtcNow, "test"));
        var controller = new ModulesAdminController(
            new InMemoryModuleRegistry([module]),
            enablement,
            new ConfigurationBuilder().AddInMemoryCollection(host ?? new Dictionary<string, string?>()).Build(),
            new InMemoryModuleConfigStore());
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                RequestServices = services,
                User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(LariClaimTypes.TenantId, "default")], "TestAuth"))
            }
        };
        return controller;
    }

    private static ModuleDescriptor Provider(string name, params ModuleParameterDefinition[] parameters)
        => new(name, ModuleCategory.ModelProvider, name) { Parameters = parameters };

    [Fact]
    public async Task AnUnknownKindIsRejectedWithTheKindsThatExist()
    {
        var controller = await CreateAsync(new ServiceCollection().BuildServiceProvider(), Provider("demo"));

        var result = await controller.ListModelOptions("demo", "pictures", TestContext.Current.CancellationToken);

        var bad = Assert.IsType<BadRequestObjectResult>(result);
        var message = (string)Get(bad.Value!, "message")!;
        Assert.Contains("'pictures'", message);
        Assert.Contains("embedding", message);
        Assert.Contains("image", message);
    }

    [Fact]
    public async Task AProviderWithSeveralKindsListsChatByDefaultAndTheAskedKindOnRequest()
    {
        var services = new ServiceCollection().AddSingleton<IChatClientProvider>(new SingleClient(new KindClient())).BuildServiceProvider();
        var controller = await CreateAsync(services, Provider("demo"));

        var chat = Assert.IsType<OkObjectResult>(await controller.ListModelOptions("demo", null, TestContext.Current.CancellationToken)).Value!;
        var chatExplicit = Assert.IsType<OkObjectResult>(await controller.ListModelOptions("demo", "CHAT", TestContext.Current.CancellationToken)).Value!;
        var embedding = Assert.IsType<OkObjectResult>(await controller.ListModelOptions("demo", "embedding", TestContext.Current.CancellationToken)).Value!;
        var image = Assert.IsType<OkObjectResult>(await controller.ListModelOptions("demo", "image", TestContext.Current.CancellationToken)).Value!;

        Assert.Equal(["chat-1"], Ids(chat));
        Assert.Null(Get(chat, "kind"));
        Assert.Equal(["chat-1"], Ids(chatExplicit));
        Assert.Equal("chat", Get(chatExplicit, "kind"));
        Assert.Equal(["embed-1", "embed-2"], Ids(embedding));
        Assert.Equal("embedding", Get(embedding, "kind"));
        var first = ((IEnumerable)Get(embedding, "models")!).Cast<object>().First();
        Assert.Equal("embedding", Get(first, "kind"));
        Assert.Equal("catalog", Get(embedding, "source"));
        Assert.Equal(["image-1"], Ids(image));
    }

    [Fact]
    public async Task AChatOnlyProviderHasNoModelsOfAnotherKindFromItsClient()
    {
        var services = new ServiceCollection().AddSingleton<IChatClientProvider>(new SingleClient(new ChatOnlyClient())).BuildServiceProvider();
        var controller = await CreateAsync(services, Provider("demo"));

        var body = Assert.IsType<OkObjectResult>(await controller.ListModelOptions("demo", "image", TestContext.Current.CancellationToken)).Value!;

        Assert.Equal(false, Get(body, "available"));
        Assert.Equal("none", Get(body, "source"));
        Assert.Empty(Ids(body));
    }

    [Fact]
    public async Task AMediaModuleListsItsModelsThroughItsCatalogWithTheResolvedParameters()
    {
        var catalog = new FakeMediaCatalog("demo-media");
        var services = new ServiceCollection().AddSingleton<IMediaModelCatalog>(catalog).BuildServiceProvider();
        var module = Provider("demo-media", new ModuleParameterDefinition("ApiKey", "Key", null, true, true));
        var controller = await CreateAsync(services, module, host: new Dictionary<string, string?> { ["Modules:demo-media:ApiKey"] = "host-key" });

        var defaults = Assert.IsType<OkObjectResult>(await controller.ListModelOptions("demo-media", null, TestContext.Current.CancellationToken)).Value!;
        var images = Assert.IsType<OkObjectResult>(await controller.ListModelOptions("demo-media", "image", TestContext.Current.CancellationToken)).Value!;
        var speech = Assert.IsType<OkObjectResult>(await controller.ListModelOptions("demo-media", "speech", TestContext.Current.CancellationToken)).Value!;

        Assert.Equal(["img-1", "img-2", "tts-1"], Ids(defaults));
        Assert.Equal(["img-1", "img-2"], Ids(images));
        Assert.Equal(["tts-1"], Ids(speech));
        Assert.Equal("catalog", Get(images, "source"));
        // The catalog got the parameters the way a client does: the host value, never a stored secret of another tenant.
        Assert.All(catalog.Configs, config => Assert.Equal("host-key", config["ApiKey"]));
        Assert.Equal([null, "image", "speech"], catalog.Kinds);
    }

    [Fact]
    public async Task AMediaModuleThatIsNotEnabledReportsAnErrorCategoryAndNoModels()
    {
        var catalog = new FakeMediaCatalog("demo-media");
        var services = new ServiceCollection().AddSingleton<IMediaModelCatalog>(catalog).BuildServiceProvider();
        var controller = await CreateAsync(services, Provider("demo-media"), enabled: false);

        var body = Assert.IsType<OkObjectResult>(await controller.ListModelOptions("demo-media", "image", TestContext.Current.CancellationToken)).Value!;

        Assert.Equal(false, Get(body, "available"));
        Assert.NotNull(Get(body, "error"));
        Assert.Empty(catalog.Kinds);
    }

    [Fact]
    public async Task AFailingMediaCatalogReportsOnlyTheCategory()
    {
        var catalog = new FakeMediaCatalog("demo-media") { Failure = new LariException(LariErrorCategory.Unauthorized, "secret provider message sk-123") };
        var services = new ServiceCollection().AddSingleton<IMediaModelCatalog>(catalog).BuildServiceProvider();
        var controller = await CreateAsync(services, Provider("demo-media"));

        var body = Assert.IsType<OkObjectResult>(await controller.ListModelOptions("demo-media", "image", TestContext.Current.CancellationToken)).Value!;

        Assert.Equal("Unauthorized", Get(body, "error"));
        Assert.Equal(false, Get(body, "available"));
    }

    [Fact]
    public async Task WhenTheMediaCatalogHasNoModelsThePriceCatalogOffersTheModelsOfThatKind()
    {
        var catalog = new FakeMediaCatalog("openai-media") { Models = [] };
        var services = new ServiceCollection()
            .AddSingleton<IMediaModelCatalog>(catalog)
            .AddSingleton<IPricingCatalog>(PricingCatalog.Embedded)
            .BuildServiceProvider();
        var controller = await CreateAsync(services, Provider("openai-media"));

        var body = Assert.IsType<OkObjectResult>(await controller.ListModelOptions("openai-media", "image", TestContext.Current.CancellationToken)).Value!;

        Assert.Equal("price-list", Get(body, "source"));
        var ids = Ids(body);
        Assert.Contains("gpt-image-2", ids);
        Assert.DoesNotContain("gpt-4o-mini", ids);
        var models = ((IEnumerable)Get(body, "models")!).Cast<object>().ToList();
        Assert.All(models, model => Assert.Equal("image", Get(model, "kind")));
    }

    [Fact]
    public async Task ThePriceCatalogFallbackFiltersByKindForAProviderWithoutAnyClient()
    {
        var services = new ServiceCollection().AddSingleton<IPricingCatalog>(PricingCatalog.Embedded).BuildServiceProvider();
        var controller = await CreateAsync(services, Provider("elevenlabs-media"));

        var speech = Assert.IsType<OkObjectResult>(await controller.ListModelOptions("elevenlabs-media", "speech", TestContext.Current.CancellationToken)).Value!;
        var transcription = Assert.IsType<OkObjectResult>(await controller.ListModelOptions("elevenlabs-media", "transcription", TestContext.Current.CancellationToken)).Value!;

        Assert.NotEmpty(Ids(speech));
        Assert.Contains("scribe_v2", Ids(transcription));
        Assert.DoesNotContain("scribe_v2", Ids(speech));
    }

    private sealed class SingleClient(IChatClient client) : IChatClientProvider
    {
        public IChatClient? GetClient(string? name = null) => client;

        public IReadOnlyList<string> GetRegisteredClientNames() => ["demo"];
    }

    private abstract class ClientBase : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    private sealed class ChatOnlyClient : ClientBase, ILariModelProvider
    {
        public Task<IReadOnlyList<LariModelInfo>> ListModelsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<LariModelInfo>>([new("chat-1", "Chat 1")]);
    }

    private sealed class KindClient : ClientBase, ILariKindModelProvider
    {
        public Task<IReadOnlyList<LariModelInfo>> ListModelsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<LariModelInfo>>([new("chat-1", "Chat 1")]);

        public Task<IReadOnlyList<LariModelInfo>> ListModelsAsync(string kind, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<LariModelInfo>>(kind switch
            {
                "embedding" => [new("embed-2", "Embed 2", Kind: "embedding"), new("embed-1", "Embed 1", Kind: "embedding")],
                "image" => [new("image-1", "Image 1", Kind: "image")],
                _ => []
            });
    }

    private sealed class FakeMediaCatalog(string moduleName) : IMediaModelCatalog
    {
        public string ModuleName => moduleName;

        public List<IReadOnlyDictionary<string, string>> Configs { get; } = [];

        public List<string?> Kinds { get; } = [];

        public Exception? Failure { get; init; }

        public IReadOnlyList<LariModelInfo>? Models { get; init; }

        public Task<IReadOnlyList<LariModelInfo>> ListModelsAsync(
            IReadOnlyDictionary<string, string> config, string? kind, CancellationToken cancellationToken = default)
        {
            Configs.Add(config);
            Kinds.Add(kind);
            if (Failure is not null)
            {
                throw Failure;
            }

            IReadOnlyList<LariModelInfo> all = Models ??
            [
                new("img-1", "Image 1", Kind: "image"),
                new("img-2", "Image 2", Kind: "image"),
                new("tts-1", "Speech 1", Kind: "speech")
            ];
            return Task.FromResult<IReadOnlyList<LariModelInfo>>(all.Where(model => kind is null || model.Kind == kind).ToList());
        }
    }
}
