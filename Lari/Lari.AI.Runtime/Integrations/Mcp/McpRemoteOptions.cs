using Lari.AI.Core.Providers.Domain;
using Microsoft.Extensions.Configuration;

namespace Lari.AI.Runtime.Integrations.Mcp;

/// <summary>
/// Operator policy for remote MCP servers (the <c>http</c> and <c>sse</c> transports), read from <c>Lari:Runtime:Mcp</c> in host
/// configuration. A tenant only supplies a URL inside the set the operator lists here. The default allows nothing: with no
/// <see cref="AllowedHosts"/> a remote MCP server cannot be saved or called.
/// </summary>
public sealed class McpRemoteOptions
{
    /// <summary>Configuration section name.</summary>
    public const string ConfigurationSection = "Lari:Runtime:Mcp";

    /// <summary>Default request timeout, in seconds.</summary>
    public const int DefaultRequestTimeoutSeconds = 30;
    /// <summary>Largest request timeout, in seconds, that may be configured.</summary>
    public const int MaxRequestTimeoutSeconds = 300;
    /// <summary>Default limit, in bytes, on one response body (4 MiB).</summary>
    public const int DefaultMaxResponseBytes = 4 * 1024 * 1024;
    /// <summary>Default limit, in bytes, on one server-sent event (4 MiB).</summary>
    public const int DefaultMaxEventBytes = 4 * 1024 * 1024;
    private const int MinimumByteLimit = 1024;
    private const int MaximumByteLimit = 64 * 1024 * 1024;

    /// <summary>
    /// Hosts a remote MCP URL may use: the exact name or a subdomain of it. An IP literal, <c>localhost</c> or a
    /// <c>*.localhost</c> name is accepted only by an exact entry. Empty (the default) means no remote MCP server.
    /// </summary>
    public IReadOnlyList<string> AllowedHosts { get; set; } = [];

    /// <summary>
    /// Accepts an <c>http</c> URL, and a connection to a loopback address, for a loopback host that is also listed by its exact
    /// name in <see cref="AllowedHosts"/> (local servers and tests). Default <c>false</c>. Every other private, link-local
    /// or reserved address stays refused.
    /// </summary>
    public bool AllowInsecureLoopback { get; set; }

    /// <summary>Time one request may take, from sending it to the end of its answer, in seconds (1 to 300).</summary>
    public int RequestTimeoutSeconds { get; set; } = DefaultRequestTimeoutSeconds;

    /// <summary>Largest answer to one request, in bytes (a JSON body, or the whole event stream that answers a POST).</summary>
    public int MaxResponseBytes { get; set; } = DefaultMaxResponseBytes;

    /// <summary>
    /// The most pages one <c>tools/list</c> or <c>resources/list</c> request follows through <c>nextCursor</c>. It only stops a
    /// server whose cursor chain never ends: when it is reached the rest is not listed and a warning is logged.
    /// </summary>
    public int MaxListPages { get; set; } = 100;

    /// <summary>Largest single server-sent event, in bytes.</summary>
    public int MaxEventBytes { get; set; } = DefaultMaxEventBytes;

    /// <summary>The OAuth sign-in of remote servers (<c>Lari:Runtime:Mcp:OAuth</c>); off by default.</summary>
    public Lari.AI.Runtime.Integrations.Mcp.OAuth.McpOAuthOptions OAuth { get; set; } = new();

    /// <summary>Reads the options from <c>Lari:Runtime:Mcp</c>. A value outside its range keeps the default.</summary>
    public static McpRemoteOptions Read(IConfiguration? configuration)
    {
        var options = new McpRemoteOptions();
        if (configuration is null)
        {
            return options;
        }

        var section = configuration.GetSection(ConfigurationSection);
        options.OAuth = Lari.AI.Runtime.Integrations.Mcp.OAuth.McpOAuthOptions.Read(configuration);
        options.AllowedHosts = ProviderEndpointPolicy.ReadOperatorHosts(
            section["AllowedHosts"],
            section.GetSection("AllowedHosts").GetChildren().Select(child => child.Value),
            []);
        if (bool.TryParse(section["AllowInsecureLoopback"], out var loopback))
        {
            options.AllowInsecureLoopback = loopback;
        }

        if (int.TryParse(section["RequestTimeoutSeconds"], out var timeout) && timeout is >= 1 and <= MaxRequestTimeoutSeconds)
        {
            options.RequestTimeoutSeconds = timeout;
        }

        if (int.TryParse(section["MaxResponseBytes"], out var maxResponse) && maxResponse is >= MinimumByteLimit and <= MaximumByteLimit)
        {
            options.MaxResponseBytes = maxResponse;
        }

        if (int.TryParse(section["MaxEventBytes"], out var maxEvent) && maxEvent is >= MinimumByteLimit and <= MaximumByteLimit)
        {
            options.MaxEventBytes = maxEvent;
        }

        if (int.TryParse(section["MaxListPages"], out var listPages) && listPages is >= 1 and <= 10_000)
        {
            options.MaxListPages = listPages;
        }

        return options;
    }
}
