using System.Collections.Concurrent;
using Lari.AI.Storage.Configuration;
using Lari.AI.Storage.Infrastructure;
using Lari.AI.Storage.Ports;

namespace Lari.AI.Storage.Application;

/// <summary>The layout a provider runs with after the marker check (<c>auto</c> resolved).</summary>
public sealed record ResolvedStorageLayout(string BasePath, bool TenantPrefix);

/// <summary>
/// What an administrator sees of one provider's layout: the configured settings and the state of the marker.
/// <c>State</c> is <c>verified</c> (checked in this process), <c>marker</c> (a marker exists and agrees), <c>fresh</c>
/// (no marker yet: it is written on first use, and <c>auto</c> then means the tenant folder is on), <c>mismatch</c> (the
/// marker disagrees with the configuration: the host refuses to resolve the provider) or <c>unavailable</c> (the
/// marker could not be read). <c>Message</c> carries the explanation for <c>mismatch</c> and nothing from the provider.
/// </summary>
public sealed record StorageLayoutState(
    string Provider,
    string BasePath,
    string TenantPrefixSetting,
    bool? TenantPrefix,
    string State,
    string? Message);

/// <summary>Thrown when the configured layout does not fit what the store holds. The message tells the operator what to do.</summary>
public sealed class StorageLayoutException(string message) : InvalidOperationException(message);

/// <summary>
/// Checks, once per provider and process, that the configured layout fits the store: it reads the layout marker
/// through the <b>raw</b> provider, writes it for a fresh store, and refuses (never moves anything) when the store
/// holds objects the layout would hide or the marker disagrees with the configuration.
/// </summary>
public sealed class StorageLayoutVerifier
{
    private readonly IReadOnlyDictionary<string, IObjectStorage> _raw;
    private readonly StorageLayoutOptions _options;
    private readonly ConcurrentDictionary<string, Lazy<Task<ResolvedStorageLayout>>> _verified = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Creates the verifier over the raw providers (before the base path is applied) and the layout options.
    /// </summary>
    public StorageLayoutVerifier(IEnumerable<IObjectStorage> rawProviders, StorageLayoutOptions options)
    {
        ArgumentNullException.ThrowIfNull(rawProviders);
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
        _raw = rawProviders
            .GroupBy(p => p.ProviderName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Last(), StringComparer.OrdinalIgnoreCase);

        // Fail at construction on a bad BasePath or TenantPrefix, naming the setting.
        foreach (var name in _raw.Keys)
        {
            _ = options.GetProvider(name);
        }
    }

    /// <summary>Verifies the layout of <paramref name="providerName"/> (once per process) and returns what applies.</summary>
    public async Task<ResolvedStorageLayout> EnsureAsync(string providerName, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerName);
        var lazy = _verified.GetOrAdd(providerName, name => new Lazy<Task<ResolvedStorageLayout>>(
            () => VerifyAsync(name, CancellationToken.None)));
        try
        {
            return await lazy.Value.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || lazy.Value.IsFaulted)
        {
            // A refusal is not cached, so a fixed setting or a repaired store is picked up on the next call.
            _verified.TryRemove(new KeyValuePair<string, Lazy<Task<ResolvedStorageLayout>>>(providerName, lazy));
            throw;
        }
    }

    /// <summary>
    /// Describes the layout of every registered provider without changing anything: it never writes the marker and never
    /// refuses; a provider that cannot be read is reported as <c>unavailable</c>.
    /// </summary>
    public async Task<IReadOnlyList<StorageLayoutState>> DescribeAsync(CancellationToken cancellationToken = default)
    {
        var result = new List<StorageLayoutState>();
        foreach (var name in _raw.Keys.Order(StringComparer.OrdinalIgnoreCase))
        {
            result.Add(await DescribeAsync(name, cancellationToken).ConfigureAwait(false));
        }

        return result;
    }

    /// <summary>Describes one registered provider (see <see cref="DescribeAsync(CancellationToken)"/>).</summary>
    public async Task<StorageLayoutState> DescribeAsync(string providerName, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerName);
        var settings = _options.GetProvider(providerName);
        var basePath = settings.BasePath;
        var mode = _options.TenantPrefix;
        var setting = mode switch
        {
            StorageTenantPrefixMode.On => "true",
            StorageTenantPrefixMode.Off => "false",
            _ => "auto",
        };

        if (_verified.TryGetValue(providerName, out var cached) && cached.IsValueCreated && cached.Value.IsCompletedSuccessfully)
        {
            var verified = cached.Value.Result;
            return new StorageLayoutState(providerName, verified.BasePath, setting, verified.TenantPrefix, "verified", null);
        }

        if (!_raw.TryGetValue(providerName, out var raw))
        {
            return new StorageLayoutState(providerName, basePath, setting, null, "unavailable", null);
        }

        try
        {
            var marker = await StorageLayoutMarker.ReadAsync(raw, StorageLayoutMarker.KeyFor(basePath), cancellationToken).ConfigureAwait(false);
            if (marker is null)
            {
                return new StorageLayoutState(providerName, basePath, setting, mode != StorageTenantPrefixMode.Off, "fresh", null);
            }

            var disagrees = marker.BasePath != basePath
                || (mode == StorageTenantPrefixMode.On && !marker.TenantPrefix)
                || (mode == StorageTenantPrefixMode.Off && marker.TenantPrefix);
            return disagrees
                ? new StorageLayoutState(providerName, basePath, setting, marker.TenantPrefix, "mismatch",
                    $"The store was initialised with BasePath '{marker.BasePath}' and TenantPrefix={marker.TenantPrefix.ToString().ToLowerInvariant()}; the configuration differs. Restore the setting, or move the objects with the provider's tools and delete the marker.")
                : new StorageLayoutState(providerName, basePath, setting, marker.TenantPrefix, "marker", null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return new StorageLayoutState(providerName, basePath, setting, null, "unavailable", null);
        }
    }

    private async Task<ResolvedStorageLayout> VerifyAsync(string providerName, CancellationToken cancellationToken)
    {
        if (!_raw.TryGetValue(providerName, out var raw))
        {
            throw new StorageLayoutException($"Storage provider '{providerName}' is not registered.");
        }

        var settings = _options.GetProvider(providerName);
        var basePath = settings.BasePath;
        var markerKey = StorageLayoutMarker.KeyFor(basePath);
        var mode = _options.TenantPrefix;

        var marker = await StorageLayoutMarker.ReadAsync(raw, markerKey, cancellationToken).ConfigureAwait(false);
        if (marker is not null)
        {
            var disagrees = marker.BasePath != basePath
                || (mode == StorageTenantPrefixMode.On && !marker.TenantPrefix)
                || (mode == StorageTenantPrefixMode.Off && marker.TenantPrefix);
            if (disagrees)
            {
                var configured = mode == StorageTenantPrefixMode.Auto ? marker.TenantPrefix.ToString().ToLowerInvariant() : mode == StorageTenantPrefixMode.On ? "true" : "false";
                throw new StorageLayoutException(
                    $"Storage provider '{providerName}' was initialised with TenantPrefix={marker.TenantPrefix.ToString().ToLowerInvariant()} " +
                    $"and BasePath '{marker.BasePath}' but the configuration says TenantPrefix={configured} and BasePath '{basePath}'. " +
                    $"Objects are not moved by Lari. Restore the setting, or move the objects with the provider's tools and delete {markerKey}.");
            }

            return new ResolvedStorageLayout(basePath, marker.TenantPrefix);
        }

        var firstKey = await raw.FindAnyObjectKeyAsync(markerKey, cancellationToken).ConfigureAwait(false);
        var tenantPrefix = mode != StorageTenantPrefixMode.Off;

        if (firstKey is not null
            && !settings.IgnoreExistingObjects
            && !(mode == StorageTenantPrefixMode.Off && basePath.Length == 0))
        {
            var shownBase = basePath.Length == 0 ? "<empty>" : basePath;
            var target = basePath.Length == 0 ? "<tenant segment>/" : $"{basePath}/<tenant segment>/";
            throw new StorageLayoutException(
                $"Storage provider '{providerName}' already holds objects that the configured layout (BasePath '{shownBase}', TenantPrefix {tenantPrefix.ToString().ToLowerInvariant()}) would hide: for example '{firstKey}'. " +
                "Lari does not move objects. Choose one: " +
                $"(a) keep the old layout: set Modules:storage:{settings.ConfigurationKey}:BasePath empty and Modules:storage:TenantPrefix=false; " +
                $"(b) move the objects yourself with the provider's tools into '{target}' (the segment of a tenant id is the id itself when it is made of letters, digits, '.', '_' and '-', see docs/storage/providers.md) and restart; " +
                $"(c) if these objects are not Lari data (a shared bucket), set Modules:storage:{settings.ConfigurationKey}:IgnoreExistingObjects=true.");
        }

        await new StorageLayoutMarker(StorageLayoutMarker.CurrentSchema, basePath, tenantPrefix)
            .WriteAsync(raw, markerKey, cancellationToken).ConfigureAwait(false);
        return new ResolvedStorageLayout(basePath, tenantPrefix);
    }
}
