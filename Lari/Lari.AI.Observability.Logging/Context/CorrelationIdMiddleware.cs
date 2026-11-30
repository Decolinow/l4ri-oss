using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Serilog.Context;

namespace Lari.AI.Observability.Logging.Context;

/// <summary>
/// Takes the correlation id from the <c>X-Correlation-Id</c> request header when it is a short plain
/// identifier, otherwise generates one, returns it in the response header and pushes it to the
/// Serilog <c>LogContext</c> as <c>correlation_id</c> for everything logged during the request.
/// </summary>
public sealed class CorrelationIdMiddleware
{
    /// <summary>Name of the request and response header.</summary>
    public const string HeaderName = "X-Correlation-Id";
    /// <summary>Name of the log property.</summary>
    public const string PropertyName = "correlation_id";
    /// <summary>Key of the correlation id in <c>HttpContext.Items</c>.</summary>
    public const string ItemKey = "lari.correlation_id";
    /// <summary>Longest accepted correlation id, in characters.</summary>
    public const int MaxLength = 64;

    private readonly RequestDelegate _next;

    /// <summary>Creates the middleware.</summary>
    public CorrelationIdMiddleware(RequestDelegate next) => _next = next ?? throw new ArgumentNullException(nameof(next));

    /// <summary>
    /// Sets the correlation id of the request, returns it in the response header and adds it to the log context.
    /// </summary>
    public async Task InvokeAsync(HttpContext context)
    {
        var id = Resolve(context.Request.Headers[HeaderName].ToString());
        context.Items[ItemKey] = id;
        context.Response.Headers[HeaderName] = id;

        using (LogContext.PushProperty(PropertyName, id))
        {
            await _next(context);
        }
    }

    /// <summary>Accepts up to 64 characters of letters, digits, '.', '_', '-' and ':'; anything else is replaced by a new id.</summary>
    public static string Resolve(string? candidate)
    {
        if (!string.IsNullOrWhiteSpace(candidate))
        {
            var trimmed = candidate.Trim();
            if (trimmed.Length <= MaxLength && trimmed.All(static c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' or ':'))
                return trimmed;
        }

        return Guid.NewGuid().ToString("N");
    }
}

/// <summary>Registers the correlation id middleware.</summary>
public static class CorrelationIdExtensions
{
    /// <summary>Registers the correlation id middleware at the start of the request pipeline.</summary>
    public static IServiceCollection AddLariCorrelationId(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IStartupFilter, CorrelationIdStartupFilter>());
        return services;
    }

    private sealed class CorrelationIdStartupFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.UseMiddleware<CorrelationIdMiddleware>();
            next(app);
        };
    }
}
