using System.Globalization;
using System.Text.RegularExpressions;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Shared.Errors;

namespace Lari.AI.Runtime.Agents.Execution.Cli;

/// <summary>What a connection's Claude Code settings produce for one attempt: the variables, and which of them carry secrets.</summary>
public sealed record ClaudeCodeEnvironmentResult(
    IReadOnlyDictionary<string, string> Variables,
    IReadOnlySet<string> SecretNames);

/// <summary>Problems found in a connection's Claude Code settings. Errors stop the host from starting; warnings are logged.</summary>
public sealed record ClaudeCodeSettingsReport(IReadOnlyList<string> Errors, IReadOnlyList<string> Warnings);

/// <summary>Values an agent (tenant-authored) can contribute; they only count for settings the host marked tenant-overridable.</summary>
public sealed record ClaudeCodeAgentHints(string? EffortLevel, int? MaxOutputTokens);

/// <summary>
/// Turns the typed Claude Code settings of a connection into the environment variables the real CLI documents
/// (https://code.claude.com/docs/en/amazon-bedrock, /google-vertex-ai, /env-vars and /llm-gateway-connect, checked 2026-11-25),
/// validates combinations the CLI would silently misread, and defines which settings a tenant may change. Only the variables
/// written in this class can reach the process, and none of them is one Lari sets itself (<see cref="Reserved"/>), so a
/// setting can never replace the private home, the bridge token or the gateway address and credential.
/// </summary>
public static partial class ClaudeCodeEnvironment
{
    /// <summary>Name of the Claude Code execution module.</summary>
    public const string ModuleName = "claude-code";
    /// <summary>Provider value for the Anthropic API.</summary>
    public const string Anthropic = "anthropic";
    /// <summary>Provider value for Claude on Amazon Bedrock.</summary>
    public const string Bedrock = "amazon-bedrock";
    /// <summary>Provider value for Claude on Google Vertex AI.</summary>
    public const string Vertex = "vertex-ai";

    /// <summary>The providers a Claude Code connection can name: the Anthropic API (or a gateway), Amazon Bedrock and Google Vertex AI.</summary>
    public static readonly IReadOnlyList<string> Providers = [Anthropic, Bedrock, Vertex];

    /// <summary>Variables Lari sets for every attempt, or sets from the connection itself; no setting and no inherited name can replace them.</summary>
    public static readonly IReadOnlySet<string> Reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "HOME", "USERPROFILE", "APPDATA", "LOCALAPPDATA", "TEMP", "TMP", "TMPDIR", "PATH", "SystemRoot", "windir", "ComSpec", "PATHEXT",
        "NO_COLOR", "CI", "CLAUDE_CONFIG_DIR", "LARI_BRIDGE_TOKEN", "ANTHROPIC_API_KEY", "ANTHROPIC_AUTH_TOKEN", "ANTHROPIC_BASE_URL",
        "ANTHROPIC_MODEL", "CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC", "DISABLE_TELEMETRY", "DISABLE_ERROR_REPORTING", "DO_NOT_TRACK",
        "CLAUDE_CODE_DISABLE_AUTO_MEMORY"
    };

    /// <summary>
    /// The settings a host may open to tenants. Credentials, endpoints, regions, projects, profiles and the provider itself are not
    /// on this list and never will be: they decide whose account is billed and where the traffic goes.
    /// </summary>
    public static readonly IReadOnlyList<string> TenantSafeSettings =
    [
        "OpusModel", "SonnetModel", "HaikuModel",
        "SubagentModel", "DisablePromptCaching",
        "DisablePromptCachingHaiku", "DisablePromptCachingSonnet",
        "DisablePromptCachingOpus", "PromptCacheTtl",
        "MaxThinkingTokens", "EffortLevel",
        "DisableAdaptiveThinking", "MaxOutputTokens"
    ];

    /// <summary>The <c>VERTEX_REGION_CLAUDE_*</c> suffixes the CLI documents.</summary>
    public static readonly IReadOnlyList<string> VertexRegionKeys =
    [
        "3_5_HAIKU", "3_5_SONNET", "3_7_SONNET", "4_0_OPUS", "4_0_SONNET", "4_1_OPUS", "4_5_OPUS", "4_5_SONNET", "4_6_OPUS", "4_6_SONNET",
        "4_7_OPUS", "4_8_OPUS", "5_5_OPUS", "5_5_SONNET", "5_OPUS", "5_SONNET", "FABLE_5", "FABLE_5_1", "FABLE_5_2", "HAIKU_4_5", "HAIKU_5_5"
    ];

    private static readonly string[] CommonInheritable = ["HTTPS_PROXY", "HTTP_PROXY", "NO_PROXY", "NODE_EXTRA_CA_CERTS", "SSL_CERT_FILE"];

    private static readonly string[] BedrockInheritable =
    [
        "AWS_ROLE_ARN", "AWS_WEB_IDENTITY_TOKEN_FILE", "AWS_ROLE_SESSION_NAME", "AWS_CONTAINER_CREDENTIALS_RELATIVE_URI",
        "AWS_CONTAINER_CREDENTIALS_FULL_URI", "AWS_CONTAINER_AUTHORIZATION_TOKEN_FILE", "AWS_EC2_METADATA_DISABLED",
        "AWS_STS_REGIONAL_ENDPOINTS", "AWS_DEFAULT_REGION"
    ];

    private static readonly string[] VertexInheritable =
        ["GOOGLE_APPLICATION_CREDENTIALS", "GOOGLE_CLOUD_PROJECT", "GCLOUD_PROJECT", "GCE_METADATA_HOST", "GCE_METADATA_IP"];

    /// <summary>The host-process variables a provider's connection may pass through (<see cref="CliClaudeCodeSettings.InheritEnvironment"/>).</summary>
    public static IReadOnlyList<string> InheritableNames(string provider) => provider switch
    {
        Bedrock => [.. CommonInheritable, .. BedrockInheritable],
        Vertex => [.. CommonInheritable, .. VertexInheritable],
        _ => CommonInheritable
    };

    private static readonly string[] Efforts = ["low", "medium", "high", "xhigh", "max"];

    /// <summary>
    /// A secret-bearing setting (the connection's <c>ApiKey</c>, <c>SecretAccessKey</c>, <c>SessionToken</c>, <c>SecretCustomHeaders</c>) can be
    /// <c>secret:&lt;key&gt;</c>, the key of a tenant secret of the profile's tenant (the secrets of the administration console). The value is read
    /// when the attempt starts, exists only in the process environment and is never logged. Without the prefix the value is taken as written.
    /// </summary>
    public const string SecretReferencePrefix = "secret:";

    /// <summary>
    /// A connection's <c>ApiKey</c> can also be <c>provider:&lt;module&gt;</c> (<c>provider:anthropic</c>, <c>provider:openai</c>,
    /// <c>provider:openrouter</c>): the <c>ApiKey</c> of that provider module for the request's tenant (the Admin > Modules page), resolved
    /// like the module's chat client resolves it (host configuration, then the tenant's stored value) when the attempt starts. The module must
    /// be the connection's own provider. The value exists only in the process environment and is never logged.
    /// </summary>
    public const string ProviderReferencePrefix = "provider:";

    /// <summary>The provider modules whose <c>ApiKey</c> a connection may reference.</summary>
    public static readonly IReadOnlyList<string> ProviderReferenceModules = ["anthropic", "openai", "openrouter"];

    /// <summary>
    /// Whether the value is a <c>provider:&lt;module&gt;</c> reference to a provider module's API key.
    /// </summary>
    public static bool IsProviderReference(string? value) => value is not null && value.StartsWith(ProviderReferencePrefix, StringComparison.Ordinal);

    /// <summary>The module named by a provider reference; <c>null</c> when the value is not one.</summary>
    public static string? ProviderReferenceModule(string? value) => IsProviderReference(value) ? value![ProviderReferencePrefix.Length..] : null;

    /// <summary>What is wrong with a <c>provider:&lt;module&gt;</c> reference on a connection of <paramref name="provider"/>, or null when it is fine (or not a reference).</summary>
    public static string? ProviderReferenceProblem(string? apiKey, string provider)
    {
        if (!IsProviderReference(apiKey)) return null;
        var module = ProviderReferenceModule(apiKey)!;
        if (!ProviderReferenceModules.Contains(module, StringComparer.Ordinal))
            return $"ApiKey is a provider reference to '{module}'; use provider:{string.Join(", provider:", ProviderReferenceModules)}.";
        if (!string.Equals(module, provider, StringComparison.Ordinal))
            return $"ApiKey provider:{module} does not match the connection's provider '{provider}'.";
        return null;
    }

    /// <summary>Whether the value is a <c>secret:&lt;key&gt;</c> reference to a tenant secret.</summary>
    public static bool IsSecretReference(string? value) => value is not null && value.StartsWith(SecretReferencePrefix, StringComparison.Ordinal);

    /// <summary>The secret key named by a secret reference; <c>null</c> when the value is not one.</summary>
    public static string? SecretReferenceKey(string? value) => IsSecretReference(value) ? value![SecretReferencePrefix.Length..] : null;

    /// <summary>Whether the key is 1 to 128 letters, digits, <c>.</c>, <c>_</c> or <c>-</c>.</summary>
    public static bool IsValidSecretKey(string? key) => key is not null && SecretKeyShape().IsMatch(key);

    [GeneratedRegex(@"^[A-Za-z0-9._-]{1,128}$", RegexOptions.CultureInvariant)]
    private static partial Regex SecretKeyShape();

    [GeneratedRegex(@"^[a-z]{2}(-[a-z]+)+-\d{1,2}$", RegexOptions.CultureInvariant)]
    private static partial Regex AwsRegion();

    [GeneratedRegex(@"^(global|us|eu|[a-z]+-[a-z]+\d+)$", RegexOptions.CultureInvariant)]
    private static partial Regex VertexLocation();

    [GeneratedRegex(@"^[a-z][a-z0-9-]{4,28}[a-z0-9]$", RegexOptions.CultureInvariant)]
    private static partial Regex GcpProject();

    [GeneratedRegex(@"^(arn:aws[a-z-]*:bedrock:|(us-gov|us|eu|apac|au|jp|ca|global)\.anthropic\.|anthropic\.claude)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex BedrockModelShape();

    [GeneratedRegex(@"^claude-[a-z0-9-]+(@\d{8})?(\[1m\])?$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex ApiModelShape();

    [GeneratedRegex(@"^[A-Za-z0-9!#$%&'*+.^_`|~-]+:\s?[^\r\n]*$", RegexOptions.CultureInvariant)]
    private static partial Regex HeaderLine();

    // ---- Validation ----------------------------------------------------------------------------------------------------

    /// <summary>
    /// Validates the Claude Code settings of a connection for <paramref name="provider"/>. Errors stop the host from starting; warnings are only logged.
    /// </summary>
    public static ClaudeCodeSettingsReport Validate(string provider, CliConnectionOptions connection, CliBudgetContainment containment)
    {
        var errors = new List<string>();
        var warnings = new List<string>();
        var s = connection.ClaudeCode;
        var label = $"connection '{connection.Id}' ({provider})";
        void Error(string message) => errors.Add($"{label}: {message}");
        void Warn(string message) => warnings.Add($"{label}: {message}");
        bool Has(string? value) => !string.IsNullOrWhiteSpace(value);

        if (!Providers.Contains(provider))
        {
            Error("Claude Code supports the providers anthropic, amazon-bedrock and vertex-ai.");
            return new ClaudeCodeSettingsReport(errors, warnings);
        }

        var awsFields = new[]
        {
            (Has(s.AwsRegion), nameof(s.AwsRegion)), (Has(s.AwsProfile), nameof(s.AwsProfile)), (Has(s.AwsSharedCredentialsFile), nameof(s.AwsSharedCredentialsFile)),
            (Has(s.AwsConfigFile), nameof(s.AwsConfigFile)), (Has(s.AccessKeyId), nameof(s.AccessKeyId)), (Has(s.SecretAccessKey), nameof(s.SecretAccessKey)),
            (Has(s.SessionToken), nameof(s.SessionToken)), (Has(s.BedrockRegionPrefix), nameof(s.BedrockRegionPrefix)),
            (Has(s.BedrockServiceTier), nameof(s.BedrockServiceTier)), (Has(s.SmallFastModelRegion), nameof(s.SmallFastModelRegion))
        };
        var vertexFields = new[]
        {
            (Has(s.VertexProjectId), nameof(s.VertexProjectId)), (Has(s.VertexRegion), nameof(s.VertexRegion)),
            (s.VertexRegionOverrides.Count > 0, nameof(s.VertexRegionOverrides)), (Has(s.GoogleApplicationCredentials), nameof(s.GoogleApplicationCredentials))
        };
        if (provider != Bedrock && awsFields.Where(f => f.Item1).Select(f => f.Item2).ToArray() is { Length: > 0 } stray)
            Error($"{string.Join(", ", stray)} are Amazon Bedrock settings; a connection uses one provider only (Bedrock and Vertex cannot be combined).");
        if (provider != Vertex && vertexFields.Where(f => f.Item1).Select(f => f.Item2).ToArray() is { Length: > 0 } strayVertex)
            Error($"{string.Join(", ", strayVertex)} are Vertex AI settings; a connection uses one provider only (Bedrock and Vertex cannot be combined).");

        if (provider != Anthropic && s.CredentialScheme == CliCredentialScheme.BearerToken)
            Error("CredentialScheme BearerToken applies to the anthropic provider only.");
        if (provider == Anthropic && s.SkipCloudAuth)
            Error("SkipCloudAuth applies to amazon-bedrock and vertex-ai only.");

        if (containment == CliBudgetContainment.Gateway && provider != Anthropic)
            Error("BudgetContainment Gateway cannot meter Amazon Bedrock or Vertex AI (signed requests and event streams); use Enforced with a spend limit on the cloud account, or the anthropic provider.");
        if (containment == CliBudgetContainment.Gateway && s.CredentialScheme == CliCredentialScheme.BearerToken)
            Error("BudgetContainment Gateway forwards the key as an API key; use CredentialScheme ApiKey.");

        switch (provider)
        {
            case Anthropic:
                if (!Has(connection.ApiKey)) Error("needs an ApiKey.");
                break;

            case Bedrock:
                if (!Has(s.AwsRegion)) Error("AwsRegion is required (the CLI otherwise falls back to us-east-1 silently, and the private home has no profile to read it from).");
                else if (!AwsRegion().IsMatch(s.AwsRegion!)) Error($"AwsRegion '{s.AwsRegion}' is not a region name such as us-east-1 (the CLI treats a malformed region as unset).");
                if (Has(s.SmallFastModelRegion) && !AwsRegion().IsMatch(s.SmallFastModelRegion!)) Error($"SmallFastModelRegion '{s.SmallFastModelRegion}' is not a region name.");
                if (Has(s.SmallFastModelRegion) && !Has(s.HaikuModel)) Warn("SmallFastModelRegion has no effect without HaikuModel.");
                if (Has(s.BedrockRegionPrefix) && !new[] { "us", "eu", "apac", "jp", "au", "global" }.Contains(s.BedrockRegionPrefix)) Error("BedrockRegionPrefix must be us, eu, apac, jp, au or global.");
                if (Has(s.BedrockServiceTier) && !new[] { "default", "flex", "priority" }.Contains(s.BedrockServiceTier)) Error("BedrockServiceTier must be default, flex or priority.");
                if (Has(s.AccessKeyId) != Has(s.SecretAccessKey)) Error("AccessKeyId and SecretAccessKey must be set together.");
                if (Has(s.SessionToken) && !(Has(s.AccessKeyId) && Has(s.SecretAccessKey))) Error("SessionToken needs AccessKeyId and SecretAccessKey.");
                if (Has(s.AwsProfile) && !Has(s.AwsSharedCredentialsFile) && !Has(s.AwsConfigFile))
                    Error("AwsProfile needs AwsSharedCredentialsFile or AwsConfigFile: the attempt runs with a private home, so ~/.aws is not visible.");
                if (Has(connection.ApiKey) && (Has(s.AccessKeyId) || Has(s.AwsProfile)))
                    Error("the ApiKey (a Bedrock API key, sent as AWS_BEARER_TOKEN_BEDROCK) cannot be combined with AWS access keys or a profile: the CLI would silently ignore the others.");
                if (s.SkipCloudAuth && !Has(connection.BaseUrl)) Error("SkipCloudAuth needs the connection's BaseUrl (the gateway that signs the requests).");
                if (s.SkipCloudAuth && (Has(connection.ApiKey) || Has(s.AccessKeyId) || Has(s.AwsProfile))) Warn("credentials are set but SkipCloudAuth is on; the CLI will not use them.");
                if (!s.SkipCloudAuth && !Has(connection.ApiKey) && !Has(s.AccessKeyId) && !Has(s.AwsProfile)
                    && !s.InheritEnvironment.Any(name => name is "AWS_ROLE_ARN" or "AWS_CONTAINER_CREDENTIALS_RELATIVE_URI" or "AWS_CONTAINER_CREDENTIALS_FULL_URI"))
                    Warn("no AWS credential source is configured (ApiKey, AccessKeyId, AwsProfile, or an inherited role variable); the CLI then depends on the instance metadata service of the host, if it is reachable.");
                if (Has(s.AwsSharedCredentialsFile) && !Path.IsPathFullyQualified(s.AwsSharedCredentialsFile!)) Error("AwsSharedCredentialsFile must be an absolute path.");
                if (Has(s.AwsConfigFile) && !Path.IsPathFullyQualified(s.AwsConfigFile!)) Error("AwsConfigFile must be an absolute path.");
                break;

            case Vertex:
                if (!Has(s.VertexProjectId)) Error("VertexProjectId is required.");
                else if (!GcpProject().IsMatch(s.VertexProjectId!)) Error("VertexProjectId is not a GCP project id.");
                if (!Has(s.VertexRegion)) Error("VertexRegion is required (the CLI otherwise falls back to us-east5 silently).");
                else if (!VertexLocation().IsMatch(s.VertexRegion!)) Error($"VertexRegion '{s.VertexRegion}' is not global, us, eu or a region such as us-east5 (the CLI treats a malformed region as unset).");
                foreach (var pair in s.VertexRegionOverrides)
                {
                    if (!VertexRegionKeys.Contains(pair.Key.Trim().ToUpperInvariant())) Error($"VertexRegionOverrides key '{pair.Key}' is not one of: {string.Join(", ", VertexRegionKeys)}.");
                    else if (!VertexLocation().IsMatch(pair.Value ?? string.Empty)) Error($"VertexRegionOverrides '{pair.Key}' is not a region.");
                }

                if (Has(connection.ApiKey)) Error("an ApiKey is not used by vertex-ai (Google credentials come from GoogleApplicationCredentials or an inherited identity); remove it.");
                if (Has(s.GoogleApplicationCredentials) && !Path.IsPathFullyQualified(s.GoogleApplicationCredentials!)) Error("GoogleApplicationCredentials must be an absolute path.");
                if (s.SkipCloudAuth && !Has(connection.BaseUrl)) Error("SkipCloudAuth needs the connection's BaseUrl (the gateway that authenticates).");
                if (!s.SkipCloudAuth && !Has(s.GoogleApplicationCredentials) && !s.InheritEnvironment.Contains("GOOGLE_APPLICATION_CREDENTIALS") && !s.InheritEnvironment.Contains("GCE_METADATA_HOST"))
                    Warn("no Google credential source is configured (GoogleApplicationCredentials or an inherited identity); the CLI then depends on the metadata server of the host, if it is reachable.");
                break;
        }

        foreach (var name in s.InheritEnvironment)
        {
            if (!InheritableNames(provider).Contains(name, StringComparer.OrdinalIgnoreCase))
                Error($"InheritEnvironment '{name}' is not allowed for {provider}; allowed: {string.Join(", ", InheritableNames(provider))}.");
        }

        foreach (var name in s.TenantOverridable)
        {
            if (!TenantSafeSettings.Contains(name, StringComparer.Ordinal))
                Error($"TenantOverridable '{name}' cannot be opened to tenants; allowed: {string.Join(", ", TenantSafeSettings)}.");
        }

        ValidateCommon(s, Error, Warn, provider, connection.Models);

        foreach (var secret in new[] { (connection.ApiKey, "ApiKey"), (s.AccessKeyId, nameof(s.AccessKeyId)), (s.SecretAccessKey, nameof(s.SecretAccessKey)), (s.SessionToken, nameof(s.SessionToken)), (s.SecretCustomHeaders, nameof(s.SecretCustomHeaders)) })
        {
            // A "provider:<module>" reference names the provider module's key and is read when the attempt starts.
            if (IsProviderReference(secret.Item1) && secret.Item2 == "ApiKey")
            {
                if (ProviderReferenceProblem(secret.Item1, provider) is { } problem) Error(problem);
                continue;
            }

            // A "secret:<key>" reference names a tenant secret and is read when the attempt starts; its value is checked then.
            if (IsSecretReference(secret.Item1))
            {
                if (!SecretKeyShape().IsMatch(SecretReferenceKey(secret.Item1)!)) Error($"{secret.Item2} is a secret reference with an invalid key; use secret:<key> with letters, digits, '.', '_' or '-'.");
                continue;
            }

            if (Has(secret.Item1) && secret.Item1!.Any(char.IsControl) && secret.Item2 != nameof(s.SecretCustomHeaders)) Error($"{secret.Item2} contains control characters.");
            // Diagnostics are scrubbed by value; a value shorter than 8 characters would not be.
            if (secret.Item2 is nameof(s.SecretAccessKey) or nameof(s.SessionToken) or nameof(s.SecretCustomHeaders) && Has(secret.Item1) && secret.Item1!.Length < 8)
                Error($"{secret.Item2} is shorter than 8 characters, too short to be removed from diagnostics.");
        }

        if (Has(s.SecretCustomHeaders) && !IsSecretReference(s.SecretCustomHeaders))
        {
            foreach (var line in s.SecretCustomHeaders!.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                if (!HeaderLine().IsMatch(line)) Error("SecretCustomHeaders must be 'Name: Value' lines separated by newlines.");
        }

        return new ClaudeCodeSettingsReport(errors, warnings);
    }

    private static void ValidateCommon(CliClaudeCodeSettings s, Action<string> error, Action<string> warn, string provider, IReadOnlyList<string> models)
    {
        if (!string.IsNullOrWhiteSpace(s.PromptCacheTtl) && s.PromptCacheTtl is not ("5m" or "1h")) error("PromptCacheTtl must be 5m or 1h.");
        if (!string.IsNullOrWhiteSpace(s.EffortLevel) && !Efforts.Contains(s.EffortLevel)) error($"EffortLevel must be one of {string.Join(", ", Efforts)}.");
        if (s.MaxThinkingTokens is { } thinking && thinking != 0 && thinking < 1024) error("MaxThinkingTokens must be 0 (off) or at least 1024.");
        if (s.MaxOutputTokens is < 1) error("MaxOutputTokens must be positive.");
        if (s.DisableAdaptiveThinking && s.MaxThinkingTokens is null) warn("DisableAdaptiveThinking has no effect without MaxThinkingTokens.");

        var named = new (string? Value, string Name)[]
        {
            (s.OpusModel, nameof(s.OpusModel)), (s.SonnetModel, nameof(s.SonnetModel)), (s.HaikuModel, nameof(s.HaikuModel)), (s.SubagentModel, nameof(s.SubagentModel))
        };
        foreach (var model in named.Where(item => !string.IsNullOrWhiteSpace(item.Value)).Concat(models.Select(model => (Value: (string?)model, Name: "Models"))))
        {
            if (ModelWarning(provider, model.Value!) is { } warning) warn($"{model.Name} '{model.Value}': {warning}");
        }
    }

    /// <summary>A warning when a model id does not look like the id format of the provider the connection selects; null when it does.</summary>
    public static string? ModelWarning(string provider, string model)
    {
        var bedrockLike = BedrockModelShape().IsMatch(model);
        switch (provider)
        {
            case Bedrock when !bedrockLike:
                return "does not look like an Amazon Bedrock id (for example us.anthropic.claude-sonnet-4-6, anthropic.claude-sonnet-5, or an inference profile ARN); the CLI passes it to Bedrock as is.";
            case Vertex when bedrockLike:
                return "looks like an Amazon Bedrock id; Vertex AI ids look like claude-sonnet-4-6 or claude-haiku-4-5@20251001.";
            case Vertex when !ApiModelShape().IsMatch(model):
                return "does not look like a Vertex AI Claude id (for example claude-opus-4-8 or claude-haiku-4-5@20251001).";
            case Anthropic when bedrockLike:
                return "looks like an Amazon Bedrock id; the Anthropic API takes ids such as claude-sonnet-5-5 (or use the amazon-bedrock provider).";
            default:
                return null;
        }
    }

    // ---- Tenant and agent layer ----------------------------------------------------------------------------------------

    /// <summary>
    /// The host settings with the tenant's values applied for the names the host opened (and only those), then the agent's hints.
    /// A tenant value that is not valid fails the attempt with an invalid-request error that names the setting, never its value
    /// of another tenant or any secret. Model settings must be a model the connection lists.
    /// </summary>
    public static CliClaudeCodeSettings Apply(
        CliClaudeCodeSettings host, IReadOnlyDictionary<string, string>? tenant, ClaudeCodeAgentHints? agent, IReadOnlyList<string> connectionModels)
    {
        var s = host.Clone();
        var open = new HashSet<string>(host.TenantOverridable, StringComparer.Ordinal);
        if (open.Count == 0) return s;

        if (tenant is not null)
        {
            foreach (var (name, value) in tenant)
            {
                if (!open.Contains(name) || string.IsNullOrWhiteSpace(value)) continue;
                SetTenantValue(s, host, name, value.Trim(), connectionModels);
            }
        }

        if (agent?.EffortLevel is { Length: > 0 } effort && open.Contains(nameof(s.EffortLevel))) s.EffortLevel = effort;
        if (agent?.MaxOutputTokens is { } maxOutput && open.Contains(nameof(s.MaxOutputTokens)))
            s.MaxOutputTokens = Math.Min(maxOutput, host.MaxOutputTokens ?? 128_000);
        return s;
    }

    private static void SetTenantValue(CliClaudeCodeSettings s, CliClaudeCodeSettings host, string name, string value, IReadOnlyList<string> models)
    {
        LariException Bad(string why) => new(LariErrorCategory.InvalidRequest, $"The tenant's Claude Code setting {name} is not valid: {why}.");
        bool Flag() => bool.TryParse(value, out var parsed) ? parsed : throw Bad("expected true or false");
        string Model() => models.Contains(value, StringComparer.Ordinal) ? value : throw Bad("it must be one of the models of the connection");
        int Number(int minimum, int maximum)
        {
            if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) || parsed < minimum || parsed > maximum)
                throw Bad($"expected a whole number from {minimum} to {maximum}");
            return parsed;
        }

        switch (name)
        {
            case nameof(s.OpusModel): s.OpusModel = Model(); break;
            case nameof(s.SonnetModel): s.SonnetModel = Model(); break;
            case nameof(s.HaikuModel): s.HaikuModel = Model(); break;
            case nameof(s.SubagentModel): s.SubagentModel = Model(); break;
            case nameof(s.DisablePromptCaching): s.DisablePromptCaching = Flag(); break;
            case nameof(s.DisablePromptCachingHaiku): s.DisablePromptCachingHaiku = Flag(); break;
            case nameof(s.DisablePromptCachingSonnet): s.DisablePromptCachingSonnet = Flag(); break;
            case nameof(s.DisablePromptCachingOpus): s.DisablePromptCachingOpus = Flag(); break;
            case nameof(s.DisableAdaptiveThinking): s.DisableAdaptiveThinking = Flag(); break;
            case nameof(s.PromptCacheTtl):
                s.PromptCacheTtl = value is "5m" or "1h" ? value : throw Bad("expected 5m or 1h");
                break;
            case nameof(s.EffortLevel):
                s.EffortLevel = Efforts.Contains(value) ? value : throw Bad($"expected one of {string.Join(", ", Efforts)}");
                break;
            case nameof(s.MaxThinkingTokens):
            {
                var thinking = Number(0, 64_000);
                if (thinking != 0 && thinking < 1024) throw Bad("expected 0 (off) or at least 1024");
                // The host's value is a ceiling; a host that turned thinking off keeps it off.
                if (host.MaxThinkingTokens is { } cap && thinking > cap) throw Bad($"it cannot exceed the host limit of {cap}");
                s.MaxThinkingTokens = thinking;
                break;
            }
            case nameof(s.MaxOutputTokens):
            {
                var output = Number(1, 128_000);
                if (host.MaxOutputTokens is { } cap && output > cap) throw Bad($"it cannot exceed the host limit of {cap}");
                s.MaxOutputTokens = output;
                break;
            }
        }
    }

    // ---- Environment ---------------------------------------------------------------------------------------------------

    /// <summary>
    /// The variables for one attempt. <paramref name="baseUrl"/> and <paramref name="credential"/> are the effective ones (the
    /// metering gateway's address and token replace the connection's when the profile meters). A false switch is never emitted:
    /// <c>DISABLE_PROMPT_CACHING</c> and its kind turn on for any value, even <c>0</c>.
    /// </summary>
    public static ClaudeCodeEnvironmentResult Build(
        string provider, CliClaudeCodeSettings s, string? baseUrl, string? credential, Func<string, string?>? hostEnvironment = null)
    {
        var variables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var secrets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Set(string name, string? value, bool secret = false)
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            variables[name] = value!;
            if (secret) secrets.Add(name);
        }

        void Switch(string name, bool on)
        {
            if (on) variables[name] = "1";
        }

        switch (provider)
        {
            case Anthropic:
                Set("ANTHROPIC_BASE_URL", baseUrl);
                Set(s.CredentialScheme == CliCredentialScheme.BearerToken ? "ANTHROPIC_AUTH_TOKEN" : "ANTHROPIC_API_KEY", credential, secret: true);
                break;

            case Bedrock:
                variables["CLAUDE_CODE_USE_BEDROCK"] = "1";
                Set("AWS_REGION", s.AwsRegion);
                Set("AWS_PROFILE", s.AwsProfile);
                Set("AWS_SHARED_CREDENTIALS_FILE", s.AwsSharedCredentialsFile);
                Set("AWS_CONFIG_FILE", s.AwsConfigFile);
                Set("AWS_ACCESS_KEY_ID", s.AccessKeyId, secret: true);
                Set("AWS_SECRET_ACCESS_KEY", s.SecretAccessKey, secret: true);
                Set("AWS_SESSION_TOKEN", s.SessionToken, secret: true);
                Set("AWS_BEARER_TOKEN_BEDROCK", credential, secret: true);
                Set("ANTHROPIC_BEDROCK_BASE_URL", baseUrl);
                Set("ANTHROPIC_BEDROCK_REGION_PREFIX", s.BedrockRegionPrefix);
                Set("ANTHROPIC_BEDROCK_SERVICE_TIER", s.BedrockServiceTier);
                Set("ANTHROPIC_SMALL_FAST_MODEL_AWS_REGION", s.SmallFastModelRegion);
                Switch("CLAUDE_CODE_SKIP_BEDROCK_AUTH", s.SkipCloudAuth);
                break;

            case Vertex:
                variables["CLAUDE_CODE_USE_VERTEX"] = "1";
                Set("ANTHROPIC_VERTEX_PROJECT_ID", s.VertexProjectId);
                Set("CLOUD_ML_REGION", s.VertexRegion);
                foreach (var pair in s.VertexRegionOverrides.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase))
                    Set("VERTEX_REGION_CLAUDE_" + pair.Key.Trim().ToUpperInvariant(), pair.Value);
                Set("GOOGLE_APPLICATION_CREDENTIALS", s.GoogleApplicationCredentials);
                Set("ANTHROPIC_VERTEX_BASE_URL", baseUrl);
                Switch("CLAUDE_CODE_SKIP_VERTEX_AUTH", s.SkipCloudAuth);
                break;
        }

        Set("ANTHROPIC_DEFAULT_OPUS_MODEL", s.OpusModel);
        Set("ANTHROPIC_DEFAULT_SONNET_MODEL", s.SonnetModel);
        Set("ANTHROPIC_DEFAULT_HAIKU_MODEL", s.HaikuModel);
        Set("CLAUDE_CODE_SUBAGENT_MODEL", s.SubagentModel);
        Switch("DISABLE_PROMPT_CACHING", s.DisablePromptCaching);
        Switch("DISABLE_PROMPT_CACHING_HAIKU", s.DisablePromptCachingHaiku);
        Switch("DISABLE_PROMPT_CACHING_SONNET", s.DisablePromptCachingSonnet);
        Switch("DISABLE_PROMPT_CACHING_OPUS", s.DisablePromptCachingOpus);
        Set("CLAUDE_CODE_PROMPT_CACHE_TTL", s.PromptCacheTtl);
        // Subagents, workflows and background work have their own variable; one setting covers both.
        Set("CLAUDE_CODE_SUBAGENT_PROMPT_CACHE_TTL", s.PromptCacheTtl);
        if (s.MaxThinkingTokens is { } thinking) variables["MAX_THINKING_TOKENS"] = thinking.ToString(CultureInfo.InvariantCulture);
        Set("CLAUDE_CODE_EFFORT_LEVEL", s.EffortLevel);
        Switch("CLAUDE_CODE_DISABLE_ADAPTIVE_THINKING", s.DisableAdaptiveThinking);
        if (s.MaxOutputTokens is { } output) variables["CLAUDE_CODE_MAX_OUTPUT_TOKENS"] = output.ToString(CultureInfo.InvariantCulture);
        Set("ANTHROPIC_CUSTOM_HEADERS", s.SecretCustomHeaders, secret: true);

        var host = hostEnvironment ?? Environment.GetEnvironmentVariable;
        foreach (var name in s.InheritEnvironment)
        {
            // Only names this provider may inherit, never one Lari or a setting above already decided, and only when the host has it.
            if (!InheritableNames(provider).Contains(name, StringComparer.OrdinalIgnoreCase) || Reserved.Contains(name) || variables.ContainsKey(name)) continue;
            if (host(name) is { Length: > 0 } value)
            {
                variables[name] = value;
                // A proxy URL can carry credentials.
                if (name.EndsWith("_PROXY", StringComparison.OrdinalIgnoreCase) && value.Contains('@')) secrets.Add(name);
            }
        }

        // The tool bridge and the metering gateway are loopback http endpoints that receive a per-attempt token: with an inherited
        // proxy, loopback is always excluded so those calls never go through it.
        if (variables.ContainsKey("HTTP_PROXY") || variables.ContainsKey("HTTPS_PROXY"))
        {
            var hosts = (variables.GetValueOrDefault("NO_PROXY") ?? string.Empty)
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
            foreach (var loopback in new[] { "127.0.0.1", "localhost", "::1" })
                if (!hosts.Contains(loopback, StringComparer.OrdinalIgnoreCase)) hosts.Add(loopback);
            variables["NO_PROXY"] = string.Join(",", hosts);
        }

        return new ClaudeCodeEnvironmentResult(variables, secrets);
    }

    // ---- Module descriptor ------------------------------------------------------------------------------------------------

    /// <summary>
    /// The <c>claude-code</c> module as the admin console shows it: the provider the host selected (read only) and the settings a
    /// tenant may be allowed to change. A value saved here is used only when the host listed the setting in
    /// <c>TenantOverridable</c> of the connection; everything else (credentials, regions, endpoints) stays in the host configuration.
    /// </summary>
    public static ModuleDescriptor Descriptor(IReadOnlyCollection<string>? hostProviders = null) => new ModuleDescriptor("claude-code", ModuleCategory.Plugins, "Claude Code CLI environment")
    {
        Parameters =
        [
            new ModuleParameterDefinition("Provider", "Provider", "Which provider the Claude Code CLI talks to: the Anthropic API (a gateway when the connection has a base URL), Amazon Bedrock or Google Vertex AI. Informational: the host chooses it on each profile connection, and this shows it when all of the host's Claude Code connections use the same one.", IsRequired: false, IsSecret: false,
                DefaultValue: hostProviders is { Count: > 0 } && hostProviders.Distinct().Count() == 1 ? hostProviders.First() : null)
                { IsReadOnly = true, Type = ModuleParameterType.Enum, AllowedValues = [new("anthropic", "Anthropic API or gateway"), new("amazon-bedrock", "Amazon Bedrock"), new("vertex-ai", "Google Vertex AI")] },
            new ModuleParameterDefinition("OpusModel", "Opus model", "Model the opus alias means to the CLI. Must be one of the models of the connection. Used only when the host opened this setting to tenants.", IsRequired: false, IsSecret: false) { Type = ModuleParameterType.String },
            new ModuleParameterDefinition("SonnetModel", "Sonnet model", "Model the sonnet alias means to the CLI. Must be one of the models of the connection.", IsRequired: false, IsSecret: false) { Type = ModuleParameterType.String },
            new ModuleParameterDefinition("HaikuModel", "Haiku model", "Model the haiku alias and the CLI's background tasks use. Must be one of the models of the connection.", IsRequired: false, IsSecret: false) { Type = ModuleParameterType.String },
            new ModuleParameterDefinition("SubagentModel", "Sub-agent model", "Default model of the CLI's sub-agents. Must be one of the models of the connection.", IsRequired: false, IsSecret: false) { Type = ModuleParameterType.String },
            new ModuleParameterDefinition("DisablePromptCaching", "Disable prompt caching", "Turn prompt caching off for all models. Caching is on by default and cuts the cost of long sessions.", IsRequired: false, IsSecret: false, DefaultValue: "false") { Type = ModuleParameterType.Bool },
            new ModuleParameterDefinition("DisablePromptCachingHaiku", "Disable caching (Haiku)", "Turn prompt caching off for the Haiku model only.", IsRequired: false, IsSecret: false, DefaultValue: "false") { Type = ModuleParameterType.Bool },
            new ModuleParameterDefinition("DisablePromptCachingSonnet", "Disable caching (Sonnet)", "Turn prompt caching off for the Sonnet model only.", IsRequired: false, IsSecret: false, DefaultValue: "false") { Type = ModuleParameterType.Bool },
            new ModuleParameterDefinition("DisablePromptCachingOpus", "Disable caching (Opus)", "Turn prompt caching off for the Opus model only.", IsRequired: false, IsSecret: false, DefaultValue: "false") { Type = ModuleParameterType.Bool },
            new ModuleParameterDefinition("PromptCacheTtl", "Prompt cache TTL", "Lifetime of cache entries for the main conversation and for subagents and background work: 5m (default) or 1h. One-hour writes cost more.", IsRequired: false, IsSecret: false) { Type = ModuleParameterType.Enum, AllowedValues = [new("5m"), new("1h")] },
            new ModuleParameterDefinition("MaxThinkingTokens", "Max thinking tokens", "Fixed extended-thinking budget (1024 or more), or 0 to turn thinking off. Cannot exceed the host's value when it sets one.", IsRequired: false, IsSecret: false) { Type = ModuleParameterType.Int, Min = 0, Max = 64000, Unit = "tokens" },
            new ModuleParameterDefinition("EffortLevel", "Effort level", "Reasoning effort of the CLI. An agent's own reasoning effort overrides it when the host opened this setting.", IsRequired: false, IsSecret: false) { Type = ModuleParameterType.Enum, AllowedValues = [new("low"), new("medium"), new("high"), new("xhigh"), new("max")] },
            new ModuleParameterDefinition("DisableAdaptiveThinking", "Disable adaptive thinking", "On Opus 4.6 and Sonnet 4.6, use the fixed thinking budget instead of adaptive reasoning. No effect on later models.", IsRequired: false, IsSecret: false, DefaultValue: "false") { Type = ModuleParameterType.Bool },
            new ModuleParameterDefinition("MaxOutputTokens", "Max output tokens", "Output token ceiling per request. Cannot exceed the host's value when it sets one.", IsRequired: false, IsSecret: false) { Type = ModuleParameterType.Int, Min = 1, Max = 128000, Unit = "tokens" }
        ]
    };
}

internal static class CliClaudeCodeSettingsExtensions
{
    public static CliClaudeCodeSettings Clone(this CliClaudeCodeSettings s) => new()
    {
        AwsRegion = s.AwsRegion, AwsProfile = s.AwsProfile, AwsSharedCredentialsFile = s.AwsSharedCredentialsFile, AwsConfigFile = s.AwsConfigFile,
        AccessKeyId = s.AccessKeyId, SecretAccessKey = s.SecretAccessKey, SessionToken = s.SessionToken, BedrockRegionPrefix = s.BedrockRegionPrefix,
        BedrockServiceTier = s.BedrockServiceTier, SmallFastModelRegion = s.SmallFastModelRegion, VertexProjectId = s.VertexProjectId,
        VertexRegion = s.VertexRegion, VertexRegionOverrides = new Dictionary<string, string>(s.VertexRegionOverrides, StringComparer.OrdinalIgnoreCase),
        GoogleApplicationCredentials = s.GoogleApplicationCredentials, SkipCloudAuth = s.SkipCloudAuth, CredentialScheme = s.CredentialScheme,
        SecretCustomHeaders = s.SecretCustomHeaders, OpusModel = s.OpusModel, SonnetModel = s.SonnetModel, HaikuModel = s.HaikuModel,
        SubagentModel = s.SubagentModel, DisablePromptCaching = s.DisablePromptCaching, DisablePromptCachingHaiku = s.DisablePromptCachingHaiku,
        DisablePromptCachingSonnet = s.DisablePromptCachingSonnet, DisablePromptCachingOpus = s.DisablePromptCachingOpus,
        PromptCacheTtl = s.PromptCacheTtl, MaxThinkingTokens = s.MaxThinkingTokens, EffortLevel = s.EffortLevel,
        DisableAdaptiveThinking = s.DisableAdaptiveThinking, MaxOutputTokens = s.MaxOutputTokens,
        InheritEnvironment = [.. s.InheritEnvironment], TenantOverridable = [.. s.TenantOverridable]
    };
}
