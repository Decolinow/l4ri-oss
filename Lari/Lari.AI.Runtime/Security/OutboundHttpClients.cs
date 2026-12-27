using Microsoft.Extensions.Configuration;

namespace Lari.AI.Runtime.Security;

/// <summary>The operator settings of the guarded outbound clients, read from <c>Lari:Runtime:OutboundHttp</c>.</summary>
public sealed class OutboundHttpOptions
{
    /// <summary>The configuration section of the options.</summary>
    public const string ConfigurationSection = "Lari:Runtime:OutboundHttp";

    /// <summary>
    /// Exact host names or IP literals that managed API tools may reach although they resolve to a loopback or private
    /// address (for example a service of the same cluster). No wildcard and no subdomain match. It does not apply to
    /// <c>fetch_url_content</c>, whose address comes from the model.
    /// </summary>
    public IReadOnlyList<string> AllowedPrivateHosts { get; set; } = [];

    /// <summary>Reads the options; <c>AllowedPrivateHosts</c> is a comma-separated value or an indexed list.</summary>
    public static OutboundHttpOptions Read(IConfiguration? configuration)
    {
        var section = configuration?.GetSection(ConfigurationSection + ":AllowedPrivateHosts");
        if (section is null)
        {
            return new OutboundHttpOptions();
        }

        var values = (section.Value ?? string.Empty).Split(',')
            .Concat(section.GetChildren().Select(child => child.Value ?? string.Empty));
        return new OutboundHttpOptions
        {
            AllowedPrivateHosts = [.. values.Select(value => value.Trim()).Where(value => value.Length > 0)]
        };
    }
}

/// <summary>
/// The HTTP clients of outbound calls whose address a user, an administrator or a model supplies. It is a type of its
/// own so that an <see cref="HttpClient"/> registered by a host, or by <c>AddHttpClient</c>, can never take their place:
/// the built-in network tools and the managed API tools ask for this type and nothing else.
/// </summary>
public sealed class OutboundHttpClients : IDisposable
{
    /// <summary>Creates the guarded clients without any exception to the address rules.</summary>
    public OutboundHttpClients()
        : this(new OutboundHttpOptions())
    {
    }

    /// <summary>Creates the guarded clients with the operator settings.</summary>
    public OutboundHttpClients(OutboundHttpOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ModelSupplied = OutboundHttpPolicy.CreateSsrfSafeHttpClient();
        // Some public sites (Wikipedia among them) refuse a request that does not say what it is.
        ModelSupplied.DefaultRequestHeaders.UserAgent.ParseAdd("Lari/1.0 (fetch_url_content)");
        ApiTools = new HttpClient(OutboundHttpPolicy.CreateSsrfSafeHandler(options.AllowedPrivateHosts));
    }

    private OutboundHttpClients(HttpClient client)
    {
        ModelSupplied = client;
        ApiTools = client;
    }

    /// <summary>The client for an address a model supplies: public destinations only.</summary>
    public HttpClient ModelSupplied { get; }

    /// <summary>The client of managed API tools: public destinations and the operator's <see cref="OutboundHttpOptions.AllowedPrivateHosts"/>.</summary>
    public HttpClient ApiTools { get; }

    /// <summary>
    /// Uses <paramref name="client"/> for every call, with no address check of its own. For tests and for offline hosts
    /// that answer in process; the caller owns what the client may reach.
    /// </summary>
    public static OutboundHttpClients FromUnguarded(HttpClient client)
    {
        ArgumentNullException.ThrowIfNull(client);
        return new OutboundHttpClients(client);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        ModelSupplied.Dispose();
        ApiTools.Dispose();
    }
}
