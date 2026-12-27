using Lari.AI.Core.Shared.Errors;
using Lari.AI.Core.Providers.Domain;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Providers.Amazon.Configuration;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;

namespace Lari.AI.Providers.Amazon.Chat;

/// <summary>Creates <see cref="BedrockChatClient"/> instances for the <c>amazon</c> module from per-tenant configuration.</summary>
/// <param name="hostPolicy">Operator list of hosts an <c>EndpointOverride</c> may use; the default (<c>amazonaws.com</c>, <c>amazonaws.com.cn</c>) is used when <see langword="null"/>.</param>
public sealed class BedrockChatClientFactory(IOptions<BedrockHostPolicy>? hostPolicy = null) : IChatClientFactory
{
    /// <summary>Module name served by this factory: <c>amazon</c>.</summary>
    public string ModuleName => "amazon";

    /// <inheritdoc/>
    /// <remarks>
    /// Reads the connection parameters (<c>Region</c> default <c>us-east-1</c>, <c>ModelId</c>, <c>AccessKey</c>, <c>SecretKey</c>, <c>SessionToken</c>, <c>ProfileName</c>, <c>MaxRetries</c>, <c>Timeout</c> as a time span,
    /// <c>EndpointOverride</c>, <c>GuardrailId</c>, <c>GuardrailVersion</c>) and the model-specific ones through <see cref="BedrockOptionsReader"/>. An invalid combination, an inconsistent credential set or an unknown profile throws a <see cref="LariException"/> of category <see cref="LariErrorCategory.InvalidRequest"/>.
    /// An <c>EndpointOverride</c> is checked against the host policy before any credential is resolved (<see cref="ArgumentException"/> on a rejection).
    /// </remarks>
    public IChatClient CreateClient(string moduleName, IReadOnlyDictionary<string, string> config)
    {
        var options = new BedrockOptions
        {
            Region = config.TryGetValue("Region", out var region) ? region : "us-east-1",
            ModelId = config.TryGetValue("ModelId", out var modelId) ? modelId : "global.amazon.nova-2-lite-v1:0",
            AccessKey = config.TryGetValue("AccessKey", out var accessKey) ? accessKey : null,
            SecretKey = config.TryGetValue("SecretKey", out var secretKey) ? secretKey : null,
            SessionToken = config.TryGetValue("SessionToken", out var sessionToken) ? sessionToken : null,
            ProfileName = config.TryGetValue("ProfileName", out var profileName) ? profileName : null,
            MaxRetries = config.TryGetValue("MaxRetries", out var maxRetries) && int.TryParse(maxRetries, out var parsedMaxRetries) ? parsedMaxRetries : null,
            Timeout = config.TryGetValue("Timeout", out var timeout) && TimeSpan.TryParse(timeout, out var parsedTimeout) ? parsedTimeout : null,
            EndpointOverride = config.TryGetValue("EndpointOverride", out var endpointOverride) ? endpointOverride : null,
            GuardrailId = config.TryGetValue("GuardrailId", out var guardrailId) ? guardrailId : null,
            GuardrailVersion = config.TryGetValue("GuardrailVersion", out var guardrailVersion) ? guardrailVersion : null
        };
        BedrockOptionsReader.Apply(options, name => config.TryGetValue(name, out var value) ? value : null);
        if (new BedrockOptionsValidator().Validate(null, options) is { Failed: true } invalid)
        {
            throw new LariException(LariErrorCategory.InvalidRequest, $"The Amazon Bedrock module configuration is invalid: {invalid.FailureMessage}");
        }

        // Signed AWS requests go to this endpoint, so it is checked before any credential is resolved.
        if (!string.IsNullOrWhiteSpace(options.EndpointOverride))
        {
            ProviderEndpointPolicy.ValidateEndpointHost(
                options.EndpointOverride, (hostPolicy?.Value ?? new BedrockHostPolicy()).AllowedEndpointHosts, "Bedrock");
        }

        (hostPolicy?.Value ?? new BedrockHostPolicy()).RequireCredentials(options);
        return new BedrockChatClient(options);
    }
}
