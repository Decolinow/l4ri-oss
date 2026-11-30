using System.Security.Cryptography.X509Certificates;
using System.Net.Security;
using Microsoft.Extensions.Configuration;

namespace Lari.AI.Observability.Logging.Sinks.Loki;

/// <summary>
/// Resolves a secret by NAME. The sink never receives credentials inline: options
/// carry only the name, and the value is read here at startup.
/// </summary>
public interface ILokiSecretResolver
{
    /// <summary>Returns the secret value, or null when no secret has that name.</summary>
    string? Resolve(string name);
}

/// <summary>
/// Default resolver: an environment variable with the given name (how Kubernetes
/// Secrets are normally mounted), then a configuration key with the given name.
/// </summary>
public sealed class ConfigurationSecretResolver : ILokiSecretResolver
{
    private readonly IConfiguration? _configuration;

    /// <summary>Creates the resolver; the configuration is optional.</summary>
    public ConfigurationSecretResolver(IConfiguration? configuration = null) => _configuration = configuration;

    /// <inheritdoc />
    public string? Resolve(string name)
    {
        var fromEnvironment = Environment.GetEnvironmentVariable(name);
        if (!string.IsNullOrEmpty(fromEnvironment)) return fromEnvironment;

        var fromConfiguration = _configuration?[name];
        return string.IsNullOrEmpty(fromConfiguration) ? null : fromConfiguration;
    }
}

/// <summary>
/// Where the sink reports its own problems. It writes to the console, never
/// through Serilog, so the sink cannot log through itself.
/// </summary>
public interface ILokiDiagnostics
{
    /// <summary>Reports a problem of the sink in the category.</summary>
    void Warn(string category, string message);
}

/// <summary>Writes diagnostics to the standard error stream.</summary>
public sealed class ConsoleLokiDiagnostics : ILokiDiagnostics
{
    /// <inheritdoc />
    public void Warn(string category, string message)
    {
        try
        {
            Console.Error.WriteLine($"[Lari.AI.Observability.Loki] {message}");
        }
        catch (Exception)
        {
            // Diagnostics must never throw into the logging pipeline.
        }
    }
}

/// <summary>Lets one message per category through per interval.</summary>
internal sealed class RateLimitedDiagnostics : ILokiDiagnostics
{
    internal static readonly TimeSpan DefaultInterval = TimeSpan.FromMinutes(1);

    private readonly ILokiDiagnostics _inner;
    private readonly TimeProvider _time;
    private readonly TimeSpan _interval;
    private readonly object _gate = new();
    private readonly Dictionary<string, DateTimeOffset> _last = [];

    internal RateLimitedDiagnostics(ILokiDiagnostics inner, TimeProvider time, TimeSpan? interval = null)
    {
        _inner = inner;
        _time = time;
        _interval = interval ?? DefaultInterval;
    }

    public void Warn(string category, string message)
    {
        var now = _time.GetUtcNow();
        lock (_gate)
        {
            if (_last.TryGetValue(category, out var previous) && now - previous < _interval) return;
            _last[category] = now;
        }

        _inner.Warn(category, message);
    }
}

/// <summary>Certificate validation that adds a custom CA to, and never replaces, the normal checks.</summary>
internal static class LokiTls
{
    /// <summary>
    /// Accepts a server certificate when the platform trusts it, or when it chains to one
    /// of <paramref name="roots"/>. Name mismatches and a missing certificate are always refused.
    /// </summary>
    internal static RemoteCertificateValidationCallback CreateValidator(X509Certificate2Collection roots) =>
        (_, certificate, _, errors) => Validate(certificate, errors, roots);

    internal static bool Validate(X509Certificate? certificate, SslPolicyErrors errors, X509Certificate2Collection roots)
    {
        if (errors == SslPolicyErrors.None) return true;
        if (certificate is null) return false;
        if ((errors & ~SslPolicyErrors.RemoteCertificateChainErrors) != SslPolicyErrors.None) return false;

        using var leaf = new X509Certificate2(certificate);
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.AddRange(roots);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        return chain.Build(leaf);
    }

    internal static X509Certificate2Collection ParseBundle(string pem)
    {
        var roots = new X509Certificate2Collection();
        roots.ImportFromPem(pem);
        if (roots.Count == 0) throw new FormatException("No certificate found in the CA bundle.");
        return roots;
    }
}
