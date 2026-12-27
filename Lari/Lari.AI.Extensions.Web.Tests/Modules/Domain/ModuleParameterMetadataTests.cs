using System.Collections;
using System.Reflection;
using System.Security.Claims;
using Lari.AI.Api.Controllers;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Runtime.Modules.Infrastructure.InMemory;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Lari.AI.Core.Providers.Domain;
using Lari.AI.Core.Providers.Ports;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Modules.Domain;

/// <summary>
/// Module parameter metadata (type, allowed values, range, unit, options source) is additive: a descriptor that
/// declares none reports an inferred type, and a saved value is validated against the effective type.
/// </summary>
public sealed class ModuleParameterMetadataTests
{
    private static ModuleParameterDefinition Param(string name, string? defaultValue = null, bool secret = false)
        => new(name, name, null, IsRequired: false, IsSecret: secret, DefaultValue: defaultValue);

    [Theory]
    [InlineData("PromptCaching", "false", ModuleParameterType.Bool)]
    [InlineData("TimeoutSeconds", "600", ModuleParameterType.Int)]
    [InlineData("BaseUrl", "https://example.test", ModuleParameterType.Url)]
    [InlineData("Region", "us-east-1", ModuleParameterType.String)]
    [InlineData("Notes", null, ModuleParameterType.String)]
    public void Resolve_InfersAConservativeTypeWhenNoneIsDeclared(string name, string? fallback, ModuleParameterType expected)
        => Assert.Equal(expected, ModuleParameterTypes.Resolve(Param(name, fallback)));

    [Fact]
    public void Resolve_SecretAlwaysWinsAndDeclaredTypeBeatsInference()
    {
        Assert.Equal(ModuleParameterType.Secret, ModuleParameterTypes.Resolve(Param("Flag", "true", secret: true)));
        Assert.Equal(ModuleParameterType.Decimal, ModuleParameterTypes.Resolve(Param("Flag", "true") with { Type = ModuleParameterType.Decimal }));
    }

    [Fact]
    public void Validate_RejectsValuesOutsideTheDeclaredType()
    {
        var number = Param("MaxRetries", "2") with { Type = ModuleParameterType.Int, Min = 0, Max = 5 };
        Assert.Null(ModuleParameterTypes.Validate(number, "3"));
        Assert.NotNull(ModuleParameterTypes.Validate(number, "6"));
        Assert.NotNull(ModuleParameterTypes.Validate(number, "-1"));
        Assert.NotNull(ModuleParameterTypes.Validate(number, "two"));

        var flag = Param("PromptCaching", "false") with { Type = ModuleParameterType.Bool };
        Assert.Null(ModuleParameterTypes.Validate(flag, "true"));
        Assert.NotNull(ModuleParameterTypes.Validate(flag, "yes"));

        var choice = Param("CacheTtl", "5m") with { Type = ModuleParameterType.Enum, AllowedValues = [new("5m"), new("1h")] };
        Assert.Null(ModuleParameterTypes.Validate(choice, "1h"));
        Assert.NotNull(ModuleParameterTypes.Validate(choice, "2h"));

        var url = Param("BaseUrl") with { Type = ModuleParameterType.Url };
        Assert.Null(ModuleParameterTypes.Validate(url, "https://api.example.test/v1"));
        Assert.NotNull(ModuleParameterTypes.Validate(url, "not a url"));
        Assert.NotNull(ModuleParameterTypes.Validate(url, "file:///etc/passwd"));
    }

    [Fact]
    public void Validate_NeverRejectsAValueForAnInferredType()
    {
        // A descriptor written before the metadata existed keeps accepting what it accepted.
        Assert.Null(ModuleParameterTypes.Validate(Param("PromptCaching", "false"), "yes"));
        Assert.Null(ModuleParameterTypes.Validate(Param("BaseUrl", "https://example.test"), "broker.example.test:9092"));
        Assert.Null(ModuleParameterTypes.Validate(Param("TimeoutSeconds", "600"), "ten"));
    }

    [Fact]
    public void Validate_AcceptsEmptyValuesAndCustomEntriesWhereAllowed()
    {
        var model = Param("Model") with
        {
            Type = ModuleParameterType.Enum,
            OptionsSource = ModuleParameterOptionsSources.ModelCatalog,
            AllowCustomValue = true
        };
        Assert.Null(ModuleParameterTypes.Validate(model, "any-new-model-id"));
        Assert.Null(ModuleParameterTypes.Validate(Param("MaxRetries") with { Type = ModuleParameterType.Int }, ""));
    }

    [Theory]
    [InlineData("v23.0", null)]
    [InlineData("v19.12", null)]
    [InlineData("2026-10-21", null)]
    [InlineData("23.0", "format")]
    [InlineData("latest", "format")]
    [InlineData("v23", "format")]
    public void Validate_AppliesTheFormatToACustomEntryOfAVersionEnum(string value, string? expectedError)
    {
        var version = Param("GraphApiVersion") with
        {
            Type = ModuleParameterType.Enum,
            AllowedValues = [new("v23.0"), new("2026-10-21")],
            AllowCustomValue = true,
            ValidationPattern = @"^(v\d+\.\d+|\d{4}-\d{2}-\d{2})$",
            FormatHint = "vMAJOR.MINOR or YYYY-MM-DD"
        };

        var error = ModuleParameterTypes.Validate(version, value);

        if (expectedError is null)
        {
            Assert.Null(error);
        }
        else
        {
            Assert.Contains(expectedError, error);
            Assert.Contains("vMAJOR.MINOR or YYYY-MM-DD", error);
        }
    }

    [Fact]
    public void Validate_FormatOfAPlainStringIsEnforcedOnlyWhenTheTypeIsDeclared()
    {
        var pattern = Param("Version") with { ValidationPattern = @"^\d{6}$" };

        Assert.Null(ModuleParameterTypes.Validate(pattern, "abc"));
        Assert.NotNull(ModuleParameterTypes.Validate(pattern with { Type = ModuleParameterType.String }, "abc"));
        Assert.Null(ModuleParameterTypes.Validate(pattern with { Type = ModuleParameterType.String }, "202511"));
    }

    private static ModulesAdminController CreateController(params ModuleDescriptor[] modules)
        => CreateController(new ServiceCollection().BuildServiceProvider(), modules);

    private static ModulesAdminController CreateController(IServiceProvider services, params ModuleDescriptor[] modules)
    {
        var controller = new ModulesAdminController(
            new InMemoryModuleRegistry(modules),
            new InMemoryModuleEnablementStore(),
            new ConfigurationBuilder().Build(),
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

    private static object? Get(object obj, string name)
        => obj.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance)?.GetValue(obj);

    [Fact]
    public async Task ListParameters_ReportsTheControlMetadata()
    {
        var controller = CreateController(new ModuleDescriptor("demo", ModuleCategory.ModelProvider, "Demo")
        {
            Parameters =
            [
                Param("Model") with
                {
                    Type = ModuleParameterType.Enum,
                    OptionsSource = ModuleParameterOptionsSources.ModelCatalog,
                    ModelKind = "image",
                    AllowCustomValue = true
                },
                Param("MaxRetries", "2") with { Type = ModuleParameterType.Int, Min = 0, Max = 5, Unit = "attempts" },
                Param("Legacy", "true")
            ]
        });

        var result = await controller.ListParameters("demo", TestContext.Current.CancellationToken);

        var body = Assert.IsType<OkObjectResult>(result).Value!;
        var parameters = ((IEnumerable)Get(body, "parameters")!).Cast<object>().ToList();
        Assert.Equal("enum", Get(parameters[0], "type"));
        Assert.Equal("model-catalog", Get(parameters[0], "optionsSource"));
        Assert.Equal("image", Get(parameters[0], "modelKind"));
        Assert.Null(Get(parameters[1], "modelKind"));
        Assert.Equal(true, Get(parameters[0], "allowCustomValue"));
        Assert.Equal("int", Get(parameters[1], "type"));
        Assert.Equal(5m, Get(parameters[1], "max"));
        Assert.Equal("attempts", Get(parameters[1], "unit"));
        Assert.Equal("bool", Get(parameters[2], "type"));
        Assert.Equal(false, Get(parameters[0], "typeInferred"));
        Assert.Equal(true, Get(parameters[2], "typeInferred"));
    }

    [Fact]
    public async Task UpdateParameter_RejectsAValueThatDoesNotFitTheType()
    {
        var controller = CreateController(new ModuleDescriptor("demo", ModuleCategory.ModelProvider, "Demo")
        {
            Parameters = [Param("MaxRetries", "2") with { Type = ModuleParameterType.Int, Min = 0, Max = 5 }]
        });

        var rejected = await controller.UpdateParameter(
            "demo", "MaxRetries", new UpdateModuleParameterRequest { Value = "9" }, TestContext.Current.CancellationToken);
        var accepted = await controller.UpdateParameter(
            "demo", "MaxRetries", new UpdateModuleParameterRequest { Value = "3" }, TestContext.Current.CancellationToken);

        Assert.IsType<BadRequestObjectResult>(rejected);
        Assert.IsType<NoContentResult>(accepted);
    }

    [Fact]
    public async Task ListModelOptions_DegradesToUnavailableWhenNoCatalogIsWired()
    {
        var controller = CreateController(new ModuleDescriptor("demo", ModuleCategory.ModelProvider, "Demo"));

        var result = await controller.ListModelOptions("demo", null, TestContext.Current.CancellationToken);

        var body = Assert.IsType<OkObjectResult>(result).Value!;
        Assert.Equal(false, Get(body, "available"));
        Assert.Empty(((IEnumerable)Get(body, "models")!).Cast<object>());
        Assert.IsType<NotFoundObjectResult>(await controller.ListModelOptions("missing", null, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ListModelOptions_ReturnsTheProviderCatalog()
    {
        var services = new ServiceCollection()
            .AddSingleton<IChatClientProvider>(new CatalogProvider())
            .BuildServiceProvider();
        var controller = CreateController(services, new ModuleDescriptor("demo", ModuleCategory.ModelProvider, "Demo"));

        var result = await controller.ListModelOptions("demo", null, TestContext.Current.CancellationToken);

        var body = Assert.IsType<OkObjectResult>(result).Value!;
        Assert.Equal(true, Get(body, "available"));
        var models = ((IEnumerable)Get(body, "models")!).Cast<object>().ToList();
        Assert.Equal(["claude-a", "claude-b"], models.Select(model => (string?)Get(model, "id")));
    }

    [Fact]
    public async Task ListModelOptions_FallsBackToTheProviderPriceListWhenTheCatalogIsEmpty()
    {
        var services = new ServiceCollection()
            .AddSingleton<IPricingProvider>(new PriceList("demo"))
            .AddSingleton<IPricingProvider>(new PriceList("other"))
            .BuildServiceProvider();
        var controller = CreateController(services, new ModuleDescriptor("demo", ModuleCategory.ModelProvider, "Demo"));

        var result = await controller.ListModelOptions("demo", null, TestContext.Current.CancellationToken);

        var body = Assert.IsType<OkObjectResult>(result).Value!;
        Assert.Equal(true, Get(body, "available"));
        Assert.Equal("price-list", Get(body, "source"));
        var models = ((IEnumerable)Get(body, "models")!).Cast<object>().Select(model => (string?)Get(model, "id")).ToList();
        // The embedding entry (no output price) and the other provider's models are not offered.
        Assert.Equal(["chat-model"], models);
    }

    private sealed class PriceList(string providerName) : IPricingProvider
    {
        public string ProviderName => providerName;

        public Task<ModelPricing?> GetPricingAsync(string modelId, CancellationToken cancellationToken = default)
            => Task.FromResult<ModelPricing?>(null);

        public Task<IEnumerable<ModelPricing>> GetAllPricingAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IEnumerable<ModelPricing>>(
                [new ModelPricing("chat-model", 1m, 2m), new ModelPricing("embed-model", 0.1m, 0m)]);
    }

    private sealed class CatalogProvider : IChatClientProvider
    {
        public IChatClient? GetClient(string? name = null) => new CatalogClient();

        public IReadOnlyList<string> GetRegisteredClientNames() => ["demo"];
    }

    private sealed class CatalogClient : IChatClient, ILariModelProvider
    {
        public Task<IReadOnlyList<LariModelInfo>> ListModelsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<LariModelInfo>>([new("claude-b", "B"), new("claude-a", "A")]);

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
