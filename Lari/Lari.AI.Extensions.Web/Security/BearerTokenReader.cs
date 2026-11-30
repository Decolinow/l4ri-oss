namespace Lari.AI.Api.Security;

/// <summary>Reads the access token from an <c>Authorization</c> header value.</summary>
internal static class BearerTokenReader
{
    private const string Prefix = "Bearer ";

    /// <summary>
    /// Returns the token of a header that starts with the <c>Bearer</c> scheme (case-insensitive); anything else, including a header that only
    /// contains the word elsewhere, yields <see langword="null"/>.
    /// </summary>
    /// <param name="authorization">Raw <c>Authorization</c> header value (may be empty).</param>
    /// <returns>The trimmed token, or <see langword="null"/> when the scheme is not Bearer or the token is blank.</returns>
    internal static string? Read(string? authorization)
    {
        if (authorization is null
            || !authorization.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var token = authorization[Prefix.Length..].Trim();
        return token.Length == 0 ? null : token;
    }
}
