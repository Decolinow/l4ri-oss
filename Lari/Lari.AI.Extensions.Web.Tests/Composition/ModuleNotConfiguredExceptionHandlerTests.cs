using System.Text.Json;
using Lari.AI.Api;
using Lari.AI.Core.Modules.Domain;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Composition;

public sealed class ModuleNotConfiguredExceptionHandlerTests
{
    [Fact]
    public void TheHandlerIsRegistered()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddLariWebApi();

        using var provider = services.BuildServiceProvider();

        Assert.Contains(provider.GetServices<IExceptionHandler>(), handler => handler is ModuleNotConfiguredExceptionHandler);
    }

    [Fact]
    public async Task AModuleThatIsNotConfigured_Is409WithTheModuleTheParameterNamesAndAStableCode()
    {
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();

        var handled = await new ModuleNotConfiguredExceptionHandler().TryHandleAsync(
            context,
            new ModuleNotConfiguredException("openrouter", ["ApiKey", "Model"]),
            TestContext.Current.CancellationToken);

        Assert.True(handled);
        Assert.Equal(StatusCodes.Status409Conflict, context.Response.StatusCode);
        context.Response.Body.Position = 0;
        using var document = await JsonDocument.ParseAsync(context.Response.Body, cancellationToken: TestContext.Current.CancellationToken);
        var root = document.RootElement;
        Assert.Equal("The provider openrouter is enabled but not configured: set ApiKey, Model in Admin > Modules", root.GetProperty("detail").GetString());
        Assert.Equal("provider_not_configured", root.GetProperty("code").GetString());
        Assert.Equal("openrouter", root.GetProperty("moduleName").GetString());
        Assert.Equal(["ApiKey", "Model"], root.GetProperty("missingParameters").EnumerateArray().Select(item => item.GetString()).ToArray());
    }

    [Fact]
    public async Task OtherExceptions_AreNotHandled()
    {
        var handled = await new ModuleNotConfiguredExceptionHandler().TryHandleAsync(
            new DefaultHttpContext(), new InvalidOperationException("x"), TestContext.Current.CancellationToken);

        Assert.False(handled);
    }
}
