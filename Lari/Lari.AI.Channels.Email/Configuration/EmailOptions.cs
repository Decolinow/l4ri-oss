namespace Lari.AI.Channels.Email.Configuration;

/// <summary>
/// Settings of the email adapter, bound from <c>Modules:email:*</c> with <c>EMAIL_*</c> environment fallbacks (for example <c>EMAIL_API_KEY</c>).
/// <see cref="MaxMessageCharacters"/> (1 to 100000) and <see cref="RequestTimeoutSeconds"/> (1 to 3600) are range-checked when the options are first used.
/// </summary>
public sealed class EmailOptions
{
    /// <summary>Email provider name (default <c>sendgrid</c>; key <c>Provider</c>). Only <c>sendgrid</c> is supported; any other value makes every send fail with <c>provider_not_supported</c>.</summary>
    public string Provider { get; set; } = "sendgrid";
    /// <summary>Base address of the provider API (default <c>https://api.sendgrid.com</c>; key <c>ApiBaseUrl</c>).</summary>
    public string ApiBaseUrl { get; set; } = "https://api.sendgrid.com";
    /// <summary>Provider API key (key <c>ApiKey</c>, secret); empty means not configured and sends fail with <c>provider_not_configured</c>.</summary>
    public string ApiKey { get; set; } = string.Empty;
    /// <summary>Verified sender address (key <c>FromAddress</c>); empty means not configured and sends fail with <c>provider_not_configured</c>.</summary>
    public string FromAddress { get; set; } = string.Empty;
    /// <summary>Sender display name (default <c>LARI</c>; key <c>FromName</c>).</summary>
    public string FromName { get; set; } = "LARI";
    /// <summary>Subject of every outbound email (default <c>A message from LARI</c>; key <c>DefaultSubject</c>).</summary>
    public string DefaultSubject { get; set; } = "A message from LARI";
    /// <summary>Longest accepted message body, in characters (default 4000, valid 1 to 100000; key <c>MaxMessageCharacters</c>).</summary>
    public int MaxMessageCharacters { get; set; } = 4_000;

    /// <summary>Time limit of one provider send, in seconds.</summary>
    public int RequestTimeoutSeconds { get; set; } = 15;
}
