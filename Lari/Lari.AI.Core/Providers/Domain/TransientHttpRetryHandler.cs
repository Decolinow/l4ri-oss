using System.Net;

namespace Lari.AI.Core.Providers.Domain;

/// <summary>
/// One repeat of a provider request that could not be served now, for the HTTP clients of providers that have no retry of their own. A
/// read (GET or HEAD) is repeated after a connection failure or a transient status (<see cref="ModelCallRetryPolicy.IsTransientStatus"/>).
/// Any other request is repeated only after a 429, which says it was refused and so was neither processed nor billed; its body is buffered
/// first so it can be sent again. The wait is the <c>Retry-After</c> of the answer or <see cref="BaseDelay"/>; an answer that asks for more
/// than <see cref="ModelCallRetryPolicy.MaximumRetryAfter"/> is returned as it is.
/// </summary>
/// <param name="delay">Waits before the repeat; <see cref="Task.Delay(TimeSpan, CancellationToken)"/> when null.</param>
public sealed class TransientHttpRetryHandler(Func<TimeSpan, CancellationToken, Task>? delay = null) : DelegatingHandler
{
    /// <summary>The wait before the repeat when the answer names none.</summary>
    public static readonly TimeSpan BaseDelay = TimeSpan.FromSeconds(1);

    private readonly Func<TimeSpan, CancellationToken, Task> _delay = delay ?? Task.Delay;

    /// <inheritdoc />
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var isRead = request.Method == HttpMethod.Get || request.Method == HttpMethod.Head;
        if (!isRead && request.Content is not null)
        {
            await request.Content.LoadIntoBufferAsync(cancellationToken).ConfigureAwait(false);
        }

        TimeSpan wait;
        try
        {
            var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            var repeat = isRead ? ModelCallRetryPolicy.IsTransientStatus(response.StatusCode) : response.StatusCode == HttpStatusCode.TooManyRequests;
            var asked = ModelCallRetryPolicy.ReadRetryAfter(response.Headers.RetryAfter);
            if (!repeat || asked > ModelCallRetryPolicy.MaximumRetryAfter)
            {
                return response;
            }

            response.Dispose();
            wait = asked ?? BaseDelay;
        }
        catch (HttpRequestException) when (isRead)
        {
            wait = BaseDelay;
        }

        await _delay(wait, cancellationToken).ConfigureAwait(false);
        return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
    }
}
