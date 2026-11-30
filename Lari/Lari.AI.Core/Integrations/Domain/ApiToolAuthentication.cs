namespace Lari.AI.Core.Integrations.Domain;

/// <summary>How an API tool authenticates its outbound request.</summary>
public enum ApiToolAuthenticationType
{
    /// <summary>No managed credential: the request carries only the configured headers.</summary>
    None,

    /// <summary>The secret is sent as <c>Authorization: Bearer {secret}</c>.</summary>
    Bearer,

    /// <summary>The secret is sent as the value of the header named by <see cref="ApiToolAuthentication.HeaderName"/>.</summary>
    ApiKey,

    /// <summary>
    /// The secret is the password and <see cref="ApiToolAuthentication.Username"/> the user name;
    /// they are sent as <c>Authorization: Basic base64(user:secret)</c>.
    /// </summary>
    Basic
}

/// <summary>
/// The authentication of an API tool. The credential itself is never part of the definition: <see cref="SecretKey"/> names a
/// tenant secret that is resolved when the tool is called.
/// </summary>
public sealed record ApiToolAuthentication(
    ApiToolAuthenticationType Type,
    string? SecretKey = null,
    string? HeaderName = null,
    string? Username = null)
{
    /// <summary>No credential.</summary>
    public static ApiToolAuthentication None { get; } = new(ApiToolAuthenticationType.None);
}
