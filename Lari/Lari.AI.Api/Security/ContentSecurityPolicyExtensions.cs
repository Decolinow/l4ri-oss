namespace Lari.AI.Api.Security;

/// <summary>
/// An opt-in <c>Content-Security-Policy</c> response header for the host. Nothing is sent unless
/// <c>SecurityHeaders:ContentSecurityPolicy</c> is set; a response that sets its own policy (the sandboxed user media, for
/// example) keeps it.
/// </summary>
internal static class ContentSecurityPolicyExtensions
{
    /// <summary>The configuration key of the policy; empty or missing means no header.</summary>
    public const string ConfigurationKey = "SecurityHeaders:ContentSecurityPolicy";

    /// <summary>Adds the middleware when the policy is configured; fails at startup when the value cannot be a header value.</summary>
    /// <param name="app">The application to add the middleware to.</param>
    /// <param name="configuration">The host configuration.</param>
    public static IApplicationBuilder UseConfiguredContentSecurityPolicy(this IApplicationBuilder app, IConfiguration configuration)
    {
        var policy = configuration[ConfigurationKey]?.Trim();
        if (string.IsNullOrEmpty(policy))
        {
            return app;
        }

        if (policy.Any(char.IsControl))
        {
            throw new InvalidOperationException($"{ConfigurationKey} must be one line without control characters.");
        }

        return app.Use(async (context, next) =>
        {
            context.Response.OnStarting(() =>
            {
                if (!context.Response.Headers.ContainsKey("Content-Security-Policy"))
                {
                    context.Response.Headers["Content-Security-Policy"] = policy;
                }

                return Task.CompletedTask;
            });
            await next();
        });
    }
}
