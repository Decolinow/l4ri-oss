using Lari.AI.Api;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Composition;

public sealed class AddLariWebApiExceptionHandlingTests
{
    [Fact]
    public void RegistersModuleExceptionHandlerAndProblemDetails()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddLariWebApi();

        using var provider = services.BuildServiceProvider();

        Assert.Contains(provider.GetServices<IExceptionHandler>(),
            handler => handler is ModuleNotEnabledExceptionHandler);
        Assert.NotNull(provider.GetService<IProblemDetailsService>());
        Assert.NotNull(provider.GetService<HealthCheckService>());
    }
}
