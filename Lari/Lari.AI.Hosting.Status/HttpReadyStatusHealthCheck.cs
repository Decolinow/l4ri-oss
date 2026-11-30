using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Lari.AI.Hosting.Status;

/// <summary>
/// Probe of a service that answers an HTTP readiness path (Loki <c>/ready</c>, Prometheus <c>/-/ready</c>): one GET without
/// redirects and without credentials. A 2xx answer is healthy; anything else is unhealthy and names only the status code.
/// </summary>
internal sealed class HttpReadyStatusHealthCheck(string label, HttpClient client, Uri readyUrl, TimeSpan? timeout = null)
    : StatusProbeCheck(label, timeout ?? DefaultTimeout)
{
    /// <summary>The named client the registration uses: no redirects, no credentials, a 3 second timeout.</summary>
    internal const string ClientName = "lari-status-probe";

    private readonly string _label = label;
    private int _lastStatus;

    protected override async Task<string?> ProbeAsync(CancellationToken cancellationToken)
    {
        using var response = await client.GetAsync(readyUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        _lastStatus = (int)response.StatusCode;
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException("not ready");
        }

        return $"{_label} is ready";
    }

    protected override HealthCheckResult Failure(Exception exception)
        => exception is HttpRequestException && _lastStatus != 0
            ? HealthCheckResult.Unhealthy($"{_label} answered HTTP {_lastStatus}")
            : base.Failure(exception);

    /// <summary>The ready URL of a service: its base URL (never with user info, query or fragment) plus the readiness path.</summary>
    internal static Uri? ReadyUrl(string? baseUrl, string readyPath)
    {
        if (string.IsNullOrWhiteSpace(baseUrl)
            || !Uri.TryCreate(baseUrl.Trim(), UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https")
            || string.IsNullOrEmpty(uri.Host))
        {
            return null;
        }

        var builder = new UriBuilder(uri) { UserName = string.Empty, Password = string.Empty, Query = string.Empty, Fragment = string.Empty };
        builder.Path = builder.Path.TrimEnd('/') + readyPath;
        return builder.Uri;
    }
}
