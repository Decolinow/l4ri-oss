using Lari.AI.Core.Shared.Errors;
using Microsoft.Extensions.Configuration;

namespace Lari.AI.Providers.Amazon.Configuration;

/// <summary>
/// Rules only the host operator sets, in host configuration (<c>Lari:Providers:Bedrock</c>). A tenant cannot widen them:
/// a tenant <c>EndpointOverride</c> outside the list is rejected when the client is created, before AWS credentials are resolved. The value is normalized first (a scheme, port and path are ignored) and a scheme other than https is refused. VPC endpoints (<c>vpce-...amazonaws.com</c>) are covered by the defaults.
/// </summary>
public sealed class BedrockHostPolicy
{
    /// <summary>Configuration section of the host policy: <c>Lari:Providers:Bedrock</c>.</summary>
    public const string ConfigurationSection = "Lari:Providers:Bedrock";

    /// <summary>Default allowed endpoint hosts: <c>amazonaws.com</c> and <c>amazonaws.com.cn</c> (and their subdomains).</summary>
    public static readonly IReadOnlyList<string> DefaultAllowedEndpointHosts = ["amazonaws.com", "amazonaws.com.cn"];

    /// <summary>
    /// Hosts the endpoint may use (exact name or subdomain), read from <c>Lari:Providers:Bedrock:AllowedEndpointHosts</c> (comma-separated or
    /// indexed children). A host that must use a gateway or a private endpoint lists it here. An IP literal,
    /// <c>localhost</c> or a <c>*.localhost</c> name is accepted only when listed by its exact name.
    /// </summary>
    public IReadOnlyList<string> AllowedEndpointHosts { get; set; } = DefaultAllowedEndpointHosts;

    /// <summary>
    /// <c>Lari:Providers:Bedrock:AllowHostCredentials</c>. Off by default: a module built from tenant configuration that has no
    /// access key pair, Bedrock API key or profile is refused instead of using the AWS credential chain of the host (environment,
    /// shared profile, instance or workload role).
    /// </summary>
    public bool AllowHostCredentials { get; set; }

    // The AWS identity a host declares in its environment. An instance role declares nothing, so it needs AllowHostCredentials.
    private static readonly string[] IdentityVariables =
        ["AWS_ACCESS_KEY_ID", "AWS_PROFILE", "AWS_WEB_IDENTITY_TOKEN_FILE", "AWS_CONTAINER_CREDENTIALS_RELATIVE_URI", "AWS_CONTAINER_CREDENTIALS_FULL_URI"];

    /// <summary>
    /// Whether a call nobody asked for (the price table's model list) may be signed. Without this the SDK walks its whole credential
    /// chain and, on a machine that is not on AWS, probes the instance metadata address each time.
    /// </summary>
    internal bool HasIdentity(BedrockOptions options, IConfiguration configuration) =>
        AllowHostCredentials || HasOwnCredentials(options)
        || IdentityVariables.Any(name => !string.IsNullOrEmpty(configuration[name]));

    private static bool HasOwnCredentials(BedrockOptions options) =>
        !string.IsNullOrEmpty(options.AccessKey) || !string.IsNullOrEmpty(options.SecretKey)
        || !string.IsNullOrEmpty(options.SessionToken) || !string.IsNullOrEmpty(options.ProfileName)
        || !string.IsNullOrEmpty(options.ApiKey);

    internal void RequireCredentials(BedrockOptions options)
    {
        if (!AllowHostCredentials && !HasOwnCredentials(options))
        {
            throw new LariException(
                LariErrorCategory.InvalidRequest,
                "The Amazon Bedrock module has no credentials of its own and this host does not lend its own. Set AccessKey and SecretKey (or ApiKey) for the tenant, or the operator sets Lari:Providers:Bedrock:AllowHostCredentials to true.");
        }
    }
}
