using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Secrets.Ports;
using Microsoft.Extensions.Configuration;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace Lari.AI.Runtime.Modules.Application;

/// <summary>
/// Shared helper for <see cref="Lari.AI.Runtime.Providers.Application.TenantAwareChatClientProvider"/> and
/// <see cref="Lari.AI.Runtime.Retrieval.Application.TenantAwareVectorStoreResolver"/>: resolves a module's
/// declared parameters through a 3-tier precedence, highest to lowest:
///
/// 1. <b>Host configuration</b> — <c>IConfiguration["Modules:{moduleName}:{parameterName}"]</c>.
///    This is the unified naming convention for module parameters: the
///    environment-variable form is <c>Modules__{moduleName}__{ParameterName}</c>
///    (standard ASP.NET Core double-underscore-to-colon mapping), e.g.
///    <c>Modules__openrouter__ApiKey</c>. Because environment variables
///    already override <c>appsettings.json</c>/code-configured defaults in
///    standard .NET configuration precedence, "environment variable" and
///    "code-configured value" are the same tier here — an operator can
///    always pin a value this way, and no tenant admin can override it.
/// 2. <b>Tenant configuration</b> (never for a <see cref="ModuleParameterDefinition.IsReadOnly"/> parameter) — <see cref="IModuleConfigStore"/>, written
///    through <c>ModulesAdminController.UpdateParameter</c>. Decrypted first
///    when <see cref="ModuleConfigValue.IsSecret"/> is set.
/// 3. <b>Declared default</b> — <see cref="ModuleParameterDefinition.DefaultValue"/>.
///
/// A parameter absent from all three tiers is simply omitted from the
/// result — the factory sees only what actually resolved to something.
/// </summary>
public static class ModuleParameterResolver
{
    /// <summary>
    /// The <see cref="IConfiguration"/> key a host uses to pin one module
    /// parameter. <paramref name="moduleName"/> matches
    /// <see cref="ModuleDescriptor.Name"/> (lowercase); <paramref name="parameterName"/>
    /// matches <see cref="ModuleParameterDefinition.Name"/> exactly (e.g.
    /// "ApiKey", "Model", "Host"). Storage-family modules
    /// (<c>storage-*</c> and the provider ids <c>aws-s3</c>, <c>gcp-gcs</c>, <c>azure-blob</c>) return the
    /// defined two-level form <c>Modules:storage:{provider}:{param}</c> (provider without the <c>storage-</c> prefix).
    /// </summary>
    public static string HostConfigKey(string moduleName, string parameterName)
    {
        if (IsStorageFamily(moduleName))
        {
            return $"Modules:storage:{StorageProviderSegment(moduleName)}:{parameterName}";
        }

        return $"Modules:{moduleName}:{parameterName}";
    }

    /// <summary>
    /// Checks all three host-config key forms <see cref="ResolveParameter"/> checks (the
    /// canonical <c>Modules:{module}:{param}</c>, the legacy flat <c>{module}:{param}</c>, and
    /// the upper-snake env-style <c>{MODULE}_{PARAM}</c>) — not just the first. Previously this
    /// only checked the first form, so a value pinned only via the second or third still
    /// resolved correctly at runtime (<see cref="ResolveParameter"/> already checked all three)
    /// but wasn't reported as host-pinned to the admin UI (a caller could attempt to edit a
    /// parameter that was, in fact, already host-controlled).
    /// </summary>
    public static bool IsHostPinned(string moduleName, string parameterName, IConfiguration? configuration)
        => TryGetHostValue(moduleName, parameterName, configuration, out _);

    /// <summary>
    /// R11: true when every
    /// <see cref="ModuleParameterDefinition.IsRequired"/> parameter this module declares
    /// resolves to a non-empty value from host configuration alone (any of the three forms
    /// above) — the signal a host operator has genuinely opted into this module at the
    /// infrastructure level, as opposed to a module with no required parameters at all (which
    /// would vacuously "pass" this check without the operator ever expressing intent). Used to
    /// decide default-enablement for the bootstrap tenant; not used for parameter resolution
    /// itself.
    /// </summary>
    public static bool AllRequiredParametersHostConfigured(ModuleDescriptor descriptor, IConfiguration? configuration)
    {
        var required = descriptor.Parameters.Where(parameter => parameter.IsRequired).ToArray();
        return required.Length > 0
            && required.All(parameter => TryGetHostValue(descriptor.Name, parameter.Name, configuration, out _));
    }

    private static bool TryGetHostValue(
        string moduleName, string parameterName, IConfiguration? configuration, out string value)
    {
        // 1. Canonical key.
        if (TryRead(configuration?[HostConfigKey(moduleName, parameterName)], out value))
        {
            return true;
        }

        // 2. Storage modules also accept the flat Modules:storage-local:{param} form.
        if (IsStorageFamily(moduleName)
            && TryRead(configuration?[$"Modules:{moduleName}:{parameterName}"], out value))
        {
            return true;
        }

        // 3. Legacy flat {module}:{param}.
        if (TryRead(configuration?[$"{moduleName}:{parameterName}"], out value))
        {
            return true;
        }

        // 4. Storage modules also accept STORAGE_{PROVIDER}_{PARAM}, the form the adapters read
        //    (STORAGE_LOCAL_ROOT_PATH, STORAGE_AWS_S3_BUCKET).
        if (IsStorageFamily(moduleName)
            && TryRead(configuration?[StorageEnvironmentKey(moduleName, parameterName)], out value))
        {
            return true;
        }

        // 5. Environment fallback: hyphens in module names map to underscores.
        var envKey = $"{moduleName.Replace('-', '_').ToUpperInvariant()}_{PascalToUpperSnakeCase(parameterName)}";
        if (TryRead(configuration?[envKey], out value))
        {
            return true;
        }

        value = "";
        return false;
    }

    /// <summary>
    /// Storage providers whose module name does not carry the <c>storage-</c> prefix but whose adapter reads
    /// <c>Modules:storage:{provider}:{param}</c> and <c>STORAGE_{PROVIDER}_{PARAM}</c>.
    /// </summary>
    private static readonly HashSet<string> UnprefixedStorageProviders =
        new(["aws-s3", "gcp-gcs", "azure-blob"], StringComparer.OrdinalIgnoreCase);

    private static bool IsStorageFamily(string moduleName)
        => moduleName.StartsWith("storage-", StringComparison.OrdinalIgnoreCase)
            || UnprefixedStorageProviders.Contains(moduleName);

    private static string StorageProviderSegment(string moduleName)
        => moduleName.StartsWith("storage-", StringComparison.OrdinalIgnoreCase)
            ? moduleName["storage-".Length..]
            : moduleName;

    private static string StorageEnvironmentKey(string moduleName, string parameterName)
        => $"STORAGE_{StorageProviderSegment(moduleName).Replace('-', '_').ToUpperInvariant()}_{PascalToUpperSnakeCase(parameterName)}";

    private static bool TryRead(string? candidate, out string value)
    {
        if (!string.IsNullOrEmpty(candidate))
        {
            value = candidate;
            return true;
        }

        value = "";
        return false;
    }

    /// <summary>
    /// Resolves the parameters of a module for the tenant from the descriptor defaults, the stored values and the configuration.
    /// </summary>
    public static async ValueTask<IReadOnlyDictionary<string, string>> ResolveAsync(
        ModuleDescriptor? descriptor,
        string tenantId,
        string moduleName,
        IModuleConfigStore? configStore,
        IConfiguration? configuration,
        ISecretEncryptionService? encryptionService,
        CancellationToken cancellationToken = default)
    {
        IReadOnlyList<ModuleConfigValue> dbValues = configStore is null
            ? []
            : await configStore.ListAsync(tenantId, moduleName, cancellationToken);
        var dbByParameter = dbValues.ToDictionary(v => v.ParameterName, StringComparer.OrdinalIgnoreCase);

        // A read-only parameter is the operator's: a row stored for it (older versions let a tenant write some) never applies.
        foreach (var parameter in descriptor?.Parameters.Where(parameter => parameter.IsReadOnly) ?? [])
        {
            dbByParameter.Remove(parameter.Name);
        }

        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var allowPlaintext = AllowsPlaintextSecrets(configuration);

        if (descriptor is not null)
        {
            foreach (var parameter in descriptor.Parameters)
            {
                var resolved = ResolveParameter(parameter, moduleName, dbByParameter, configuration, encryptionService, allowPlaintext);
                if (resolved is not null)
                {
                    result[parameter.Name] = resolved;
                }
            }
        }

        // Defensive fallback (DB precedence) for parameters the descriptor
        // doesn't declare — e.g. the descriptor is unavailable, or a stored
        // value predates a Parameters change — so nothing that resolved
        // before this method existed silently stops resolving.
        foreach (var (parameterName, value) in dbByParameter)
        {
            if (!result.ContainsKey(parameterName))
            {
                result[parameterName] = value.IsSecret
                    ? Decrypt(value.Value, moduleName, parameterName, encryptionService, allowPlaintext)
                    : value.Value;
            }
        }

        return result;
    }

    /// <summary>
    /// The values of the module's ceiling parameters (<see cref="ModuleParameterDefinition.AgentOverrideCeiling"/>) an operator
    /// actually set, from <paramref name="resolved"/>: a host-pinned value or one a tenant stored. The declared default is not
    /// a limit, so an agent may go above it. The agent layer uses these as the highest value an agent may choose.
    /// </summary>
    public static async ValueTask<IReadOnlyDictionary<string, string>> ResolveOperatorLimitsAsync(
        ModuleDescriptor descriptor,
        string tenantId,
        string moduleName,
        IModuleConfigStore? configStore,
        IConfiguration? configuration,
        IReadOnlyDictionary<string, string> resolved,
        CancellationToken cancellationToken = default)
    {
        var ceilings = descriptor.Parameters.Where(parameter => parameter.AgentOverrideCeiling).ToArray();
        var limits = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (ceilings.Length == 0)
        {
            return limits;
        }

        IReadOnlyList<ModuleConfigValue> stored = configStore is null
            ? []
            : await configStore.ListAsync(tenantId, moduleName, cancellationToken);
        foreach (var parameter in ceilings)
        {
            var isOperatorSet = IsHostPinned(moduleName, parameter.Name, configuration)
                || stored.Any(value => value.ParameterName.Equals(parameter.Name, StringComparison.OrdinalIgnoreCase));
            if (isOperatorSet && resolved.TryGetValue(parameter.Name, out var value) && !string.IsNullOrEmpty(value))
            {
                limits[parameter.Name] = value;
            }
        }

        return limits;
    }

    private static string? ResolveParameter(
        ModuleParameterDefinition parameter,
        string moduleName,
        IReadOnlyDictionary<string, ModuleConfigValue> dbByParameter,
        IConfiguration? configuration,
        ISecretEncryptionService? encryptionService,
        bool allowPlaintext)
    {
        if (TryGetHostValue(moduleName, parameter.Name, configuration, out var hostValue))
        {
            return hostValue;
        }

        if (dbByParameter.TryGetValue(parameter.Name, out var dbValue))
        {
            return dbValue.IsSecret
                ? Decrypt(dbValue.Value, moduleName, parameter.Name, encryptionService, allowPlaintext)
                : dbValue.Value;
        }

        return string.IsNullOrEmpty(parameter.DefaultValue) ? null : parameter.DefaultValue;
    }

    private static string PascalToUpperSnakeCase(string input)
    {
        if (string.IsNullOrEmpty(input)) return input;
        var sb = new StringBuilder(input.Length * 2);
        for (var i = 0; i < input.Length; i++)
        {
            if (i > 0 && char.IsUpper(input[i]))
                sb.Append('_');
            sb.Append(char.ToUpperInvariant(input[i]));
        }
        return sb.ToString();
    }

    /// <summary>
    /// Host configuration key that lets a host keep using stored secret values that are not
    /// encrypted. Default <c>false</c>: an unreadable or plaintext secret is refused.
    /// </summary>
    public const string AllowPlaintextSecretsConfigKey = "Secrets:AllowPlaintextSecrets";

    private static bool AllowsPlaintextSecrets(IConfiguration? configuration)
        => bool.TryParse(configuration?[AllowPlaintextSecretsConfigKey], out var allowed) && allowed;

    /// <summary>
    /// Returns the plain value of a stored secret, or throws. A secret that cannot be decrypted, or
    /// that is stored as plaintext while it must be encrypted, is never passed on: it would reach a
    /// provider as an API key, and the provider's error message could echo it.
    /// </summary>
    private static string Decrypt(
        string storedValue,
        string moduleName,
        string parameterName,
        ISecretEncryptionService? encryptionService,
        bool allowPlaintext)
    {
        if (string.IsNullOrEmpty(storedValue))
        {
            return storedValue;
        }

        if (encryptionService is null)
        {
            if (allowPlaintext)
            {
                return storedValue;
            }

            throw Refuse(moduleName, parameterName, "no_encryption_service",
                "no secret encryption service is registered, so the stored value cannot be read");
        }

        var separatorIndex = storedValue.IndexOf('.');
        if (separatorIndex <= 0)
        {
            if (allowPlaintext)
            {
                return storedValue;
            }

            throw Refuse(moduleName, parameterName, "plaintext",
                "the stored value is not encrypted");
        }

        var iv = storedValue[..separatorIndex];
        var encryptedValue = storedValue[(separatorIndex + 1)..];

        if (allowPlaintext && !SecretIvFormat.LooksLikeIv(iv))
        {
            return storedValue;
        }

        try
        {
            return encryptionService.Decrypt(encryptedValue, iv);
        }
        catch (Exception exception) when (exception is CryptographicException or FormatException)
        {
            throw Refuse(moduleName, parameterName, "undecryptable",
                "the stored value could not be decrypted (wrong key, tampered or damaged value)", exception);
        }
    }

    private static InvalidOperationException Refuse(
        string moduleName, string parameterName, string reason, string detail, Exception? inner = null)
    {
        LariDiagnostics.SecretsRefusedCounter.Add(
            1,
            new KeyValuePair<string, object?>("module", moduleName),
            new KeyValuePair<string, object?>("reason", reason));
        Activity.Current?.AddEvent(new ActivityEvent(
            "lari.secret.refused",
            tags: new ActivityTagsCollection
            {
                ["module"] = moduleName,
                ["parameter"] = parameterName,
                ["reason"] = reason,
            }));

        return new InvalidOperationException(
            $"Secret parameter '{parameterName}' of module '{moduleName}' was refused: {detail}. " +
            $"Re-save the value through the module configuration, run ModuleSecretMigration.ReencryptPlaintextAsync " +
            $"for a plaintext value, or set '{AllowPlaintextSecretsConfigKey}' to true as a temporary compatibility option.",
            inner);
    }
}

/// <summary>Recognises the nonce part of a stored <c>iv.encryptedValue</c> secret.</summary>
internal static class SecretIvFormat
{
    private const string VersionTwoPrefix = "v2:";
    private const string VersionThreePrefix = "v3:";

    public static bool LooksLikeIv(string iv)
    {
        var candidate = iv;
        if (iv.StartsWith(VersionThreePrefix, StringComparison.Ordinal))
        {
            // "v3:{keyId}:{nonce}": the key id sits between the prefix and the nonce.
            var separator = iv.IndexOf(':', VersionThreePrefix.Length);
            if (separator <= VersionThreePrefix.Length)
            {
                return false;
            }

            candidate = iv[(separator + 1)..];
        }
        else if (iv.StartsWith(VersionTwoPrefix, StringComparison.Ordinal))
        {
            candidate = iv[VersionTwoPrefix.Length..];
        }

        Span<byte> buffer = stackalloc byte[64];
        return Convert.TryFromBase64String(candidate, buffer, out var written) && written is 12 or 16;
    }
}
