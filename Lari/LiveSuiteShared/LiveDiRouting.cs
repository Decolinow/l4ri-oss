using Lari.AI.Testing.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Options;

namespace Lari.AI.LiveSuites;

/// <summary>
/// Routes every <c>HttpClient</c> of a dependency injection container through the live suite, shared by source. In the dry
/// run the primary handler of every client (publish, status, delete, upload) is replaced by the guarded fake, so a host that
/// does not end in <c>.invalid</c> is refused before it can leave the process; live, the handler registered by the adapter
/// (which never follows a redirect) is left alone. In both modes the action budget counts the requests.
/// </summary>
internal static class LiveDiRouting
{
    /// <summary>Applies the routing to every named and typed client of <paramref name="services"/>.</summary>
    public static IServiceCollection RouteLiveHttp(
        this IServiceCollection services, LiveSuite suite, Func<HttpMessageHandler> fake, LiveActionBudget budget)
    {
        services.PostConfigureAll<HttpClientFactoryOptions>(options => options.HttpMessageHandlerBuilderActions.Add(builder =>
        {
            if (suite.DryRun) builder.PrimaryHandler = suite.CreateHandler(fake);
            builder.AdditionalHandlers.Add(budget.CreateHandler());
        }));
        return services;
    }
}
