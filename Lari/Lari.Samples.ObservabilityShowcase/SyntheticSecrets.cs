namespace Lari.Samples.ObservabilityShowcase;

/// <summary>
/// The values the workload injects into its logs to show the default redaction. Every value is synthetic. The secret-shaped
/// ones are assembled at run time from fragments, so no complete key, token or header appears as a literal in the
/// repository (a secret scanner has nothing to flag) and the same strings are available to tests that assert they never
/// reach an output.
/// </summary>
public static class SyntheticSecrets
{
    /// <summary>An API key in the <c>sk-</c> shape.</summary>
    public static string ApiKey { get; } = string.Concat("sk", "-", "synthetic", "-", "0123456789abcdef", "ghijklmn");

    /// <summary>A bearer token value.</summary>
    public static string BearerToken { get; } = string.Concat("synthetic", ".", "bearer", ".", "0123456789abcdefghij");

    /// <summary>A JWT-shaped token: three base64url parts, the first two decoding to harmless JSON.</summary>
    public static string JwtShaped { get; } = string.Join(
        '.',
        Base64Url("{\"alg\":\"none\",\"typ\":\"JWT\"}"),
        Base64Url("{\"sub\":\"synthetic-subject\"}"),
        Base64Url("synthetic-signature"));

    /// <summary>A formatted CPF with valid check digits (the well-known documentation number).</summary>
    public const string Cpf = "111.444.777-35";

    /// <summary>A formatted CNPJ with valid check digits (the well-known documentation number).</summary>
    public const string Cnpj = "11.222.333/0001-81";

    /// <summary>An e-mail address on a reserved test domain.</summary>
    public const string Email = "maria.exemplo@example.test";

    /// <summary>A phone number in the international shape.</summary>
    public const string Phone = "+55 11 91234-5678";

    /// <summary>A database password.</summary>
    public static string Password { get; } = string.Concat("synthetic", "-", "db", "-", "password");

    /// <summary>A connection string with an embedded password.</summary>
    public static string ConnectionString { get; } = string.Concat("Host=db.example.test;User=app;Password=", Password);

    /// <summary>Every injected value, for a test or a final scan of the output.</summary>
    public static IReadOnlyList<string> All { get; } =
    [
        ApiKey,
        BearerToken,
        JwtShaped,
        Cpf,
        Cnpj,
        Email,
        Phone,
        Password,
        ConnectionString,
    ];

    private static string Base64Url(string value) =>
        Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(value)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
