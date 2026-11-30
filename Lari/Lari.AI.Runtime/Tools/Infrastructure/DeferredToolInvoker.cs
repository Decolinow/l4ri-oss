using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Microsoft.Extensions.DependencyInjection;

namespace Lari.AI.Runtime.Tools.Infrastructure;

/// <summary>
/// Breaks a real circular DI dependency discovered while investigating a long-standing end-to-end
/// hang: <c>IPlaceholderTextSubstitutionService</c> needs an
/// <see cref="IToolInvoker"/> (to resolve <c>${{tool:...}}</c>-style placeholders), and
/// <c>ManagedToolInvoker</c> — one of the two invokers <see cref="IToolInvoker"/>'s own
/// singleton factory composes — needs <c>IPlaceholderTextSubstitutionService</c> (to substitute
/// placeholders in API tool/MCP templates before invoking). Resolving <see cref="IToolInvoker"/>
/// eagerly during <c>IPlaceholderTextSubstitutionService</c>'s construction re-enters the
/// still-in-progress <see cref="IToolInvoker"/> singleton factory, which re-enters
/// <c>IPlaceholderTextSubstitutionService</c>'s factory again, forever — an unbounded synchronous
/// recursion (not a thread-pool starvation issue, which was the original, incorrect hypothesis)
/// that terminates the process with an uncatchable <see cref="StackOverflowException"/>.
/// <para>
/// This defers the actual <see cref="IToolInvoker"/> resolution to first use. By the time a
/// placeholder actually needs to invoke a tool, the real <see cref="IToolInvoker"/> singleton has
/// already finished constructing (this type's own construction, unlike a direct
/// <c>GetRequiredService&lt;IToolInvoker&gt;()</c> call, doesn't touch the container at all), so
/// the deferred call below resolves instantly against the already-cached singleton.
/// </para>
/// </summary>
public sealed class DeferredToolInvoker : IToolInvoker
{
    private readonly IServiceProvider _services;
    private IToolInvoker? _resolved;

    /// <summary>
    /// Creates the invoker; the real <see cref="IToolInvoker"/> is taken from <paramref name="services"/> on first use.
    /// </summary>
    public DeferredToolInvoker(IServiceProvider services)
    {
        _services = services;
    }

    /// <inheritdoc />
    public ValueTask<ToolInvocationResult> InvokeAsync(
        ToolInvocationContext context, CancellationToken cancellationToken = default)
        => (_resolved ??= _services.GetRequiredService<IToolInvoker>())
            .InvokeAsync(context, cancellationToken);
}
