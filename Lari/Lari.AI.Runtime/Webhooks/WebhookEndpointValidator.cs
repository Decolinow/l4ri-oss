using System.Net;
using Lari.AI.Core.Generation.Download;
using Lari.AI.Runtime.Security;

namespace Lari.AI.Runtime.Webhooks;

/// <summary>
/// Checks the address of a webhook before it is stored: https, no credentials in the address, a host that is not an internal name, and a
/// host that resolves only to public addresses (the same address policy as the other outbound calls: loopback, private, link-local, cloud
/// metadata and multicast ranges are refused). Each delivery is checked again when the connection is made, so a name that later resolves
/// to an internal address is still refused.
/// </summary>
public sealed class WebhookEndpointValidator
{
    private const string BlockedMessage = "The host does not resolve, or resolves to a network address that outbound calls may not reach.";

    private readonly WebhookOptions _options;
    private readonly Func<string, CancellationToken, Task<IPAddress[]>>? _resolver;

    /// <summary>Creates the validator; <paramref name="resolver"/> replaces DNS (for tests).</summary>
    public WebhookEndpointValidator(WebhookOptions? options = null, Func<string, CancellationToken, Task<IPAddress[]>>? resolver = null)
    {
        _options = options ?? new WebhookOptions();
        _resolver = resolver;
    }

    /// <summary>Returns the reason the address cannot be used, or <c>null</c> when it can.</summary>
    public async ValueTask<string?> ValidateAsync(string? url, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(url) || url.Length > 2000 || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
        {
            return "The address must be an absolute URL of at most 2000 characters.";
        }

        if (uri.Scheme != Uri.UriSchemeHttps && !(_options.AllowInsecureHttp && uri.Scheme == Uri.UriSchemeHttp))
        {
            return "The address must use https.";
        }

        if (!string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Fragment))
        {
            return "The address must not contain credentials or a fragment.";
        }

        var host = uri.IdnHost.ToLowerInvariant();
        if (host == "localhost" || host.EndsWith(".localhost", StringComparison.Ordinal) || host.EndsWith(".local", StringComparison.Ordinal)
            || host.EndsWith(".internal", StringComparison.Ordinal) || host.EndsWith(".cluster.local", StringComparison.Ordinal)
            || (!host.Contains('.') && !IPAddress.TryParse(host.Trim('[', ']'), out _)))
        {
            return "The address must name a public host, not an internal one.";
        }

        try
        {
            var addresses = await DownloadDestinationGuard.ResolveAllowedAsync(host, _resolver, cancellationToken);
            if (addresses.Any(OutboundHttpPolicy.IsBlockedAddress))
            {
                return BlockedMessage;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return BlockedMessage;
        }

        return null;
    }
}
