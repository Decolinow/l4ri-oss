using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;

namespace Lari.AI.Runtime.Identity.Caching;

/// <summary>
/// The one circuit of the access cache: after a failure of the shared layer no lookup asks it for <c>CircuitOpen</c>, so a Redis that is
/// down costs one failed call per period instead of one per request. While it is open the stores answer and the in-process layer is not
/// trusted (a revocation announced through the shared layer could be missed).
/// </summary>
public sealed class AccessCacheCircuit(TimeProvider clock, TimeSpan openFor)
{
    private long _openUntilTicks;

    /// <summary>Whether the circuit is open: the shared layer is not asked.</summary>
    public bool IsOpen => clock.GetUtcNow().UtcTicks < Interlocked.Read(ref _openUntilTicks);

    /// <summary>Opens the circuit for the configured period.</summary>
    public void Trip() => Interlocked.Exchange(ref _openUntilTicks, (clock.GetUtcNow() + openFor).UtcTicks);
}

/// <summary>
/// The in-process layer (L1): a bounded dictionary of resolved access with a lifetime. An entry also carries the generation of its tenant
/// when it was computed; the coordinator bumps the generation on every invalidation, which kills the tenant's entries at once without
/// walking them.
/// </summary>
internal sealed class AccessL1Cache(int maxEntries, TimeProvider clock)
{
    internal sealed record Entry(EffectiveAccess Access, long ExpiresAtTicks, AccessCacheCoordinator.Generation Generation);

    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private int _evicting;

    public int Count => _entries.Count;

    public static string Key(string tenantId, string userId) => tenantId + "\n" + userId;

    public bool TryGet(string key, AccessCacheCoordinator.Generation generation, out EffectiveAccess access)
    {
        if (_entries.TryGetValue(key, out var entry))
        {
            if (entry.Generation == generation && entry.ExpiresAtTicks > clock.GetUtcNow().UtcTicks)
            {
                access = entry.Access;
                return true;
            }

            _entries.TryRemove(new KeyValuePair<string, Entry>(key, entry));
        }

        access = default!;
        return false;
    }

    public void Set(string key, EffectiveAccess access, AccessCacheCoordinator.Generation generation, TimeSpan ttl)
    {
        if (_entries.Count >= maxEntries)
        {
            Evict();
        }

        _entries[key] = new Entry(access, (clock.GetUtcNow() + ttl).UtcTicks, generation);
    }

    public void Clear() => _entries.Clear();

    // Drops what expired; when the cache is still full, drops a tenth of it. One thread evicts at a time.
    private void Evict()
    {
        if (Interlocked.CompareExchange(ref _evicting, 1, 0) != 0)
        {
            return;
        }

        try
        {
            var now = clock.GetUtcNow().UtcTicks;
            foreach (var pair in _entries)
            {
                if (pair.Value.ExpiresAtTicks <= now)
                {
                    _entries.TryRemove(pair);
                }
            }

            if (_entries.Count >= maxEntries)
            {
                foreach (var pair in _entries.Take(Math.Max(1, maxEntries / 10)))
                {
                    _entries.TryRemove(pair);
                }
            }
        }
        finally
        {
            Volatile.Write(ref _evicting, 0);
        }
    }
}

/// <summary>
/// Serialises the access a lookup resolved and protects it against forgery: a value is the version, an HMAC-SHA256 and the JSON payload.
/// The MAC covers the context (tenant, cache key, epoch) with length prefixes, so a value cannot be moved to another tenant, user or
/// epoch, and is checked in constant time. A value that does not verify (or verifies but says something else than the request asked) is
/// a miss. The key is derived (HKDF-SHA256, a fixed context) from the host's secret-encryption key material, which every replica has.
/// A value is always sealed with the current key; it is also accepted when it verifies under one of the previous keys (derived from
/// <c>LARI_ENCRYPTION_PREVIOUS_KEYS</c>), so rotating the key does not turn every cached value into a forgery until the cache expires.
/// </summary>
public sealed class AccessCacheValueCodec
{
    private const string Version = "v1.";
    private static readonly byte[] KeyInfo = "lari-acp-cache"u8.ToArray();
    private static readonly byte[] MacContext = "lari-acp-cache-value-v1"u8.ToArray();
    private readonly byte[] _key;
    private readonly byte[][] _previousKeys;

    /// <summary>
    /// Creates the codec from the MAC key. Throws <see cref="ArgumentException"/> when the key is shorter than 16 bytes.
    /// </summary>
    public AccessCacheValueCodec(byte[] key)
        : this(key, [])
    {
    }

    /// <summary>
    /// Creates the codec from the MAC key that seals and the retired keys that are still accepted when a value is opened.
    /// Throws <see cref="ArgumentException"/> when a key is shorter than 16 bytes.
    /// </summary>
    public AccessCacheValueCodec(byte[] key, IEnumerable<byte[]> previousKeys)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(previousKeys);
        if (key.Length < 16)
        {
            throw new ArgumentException("The access cache MAC key is too short.", nameof(key));
        }

        _key = key;
        _previousKeys = previousKeys.Select(previous =>
            previous is { Length: >= 16 } ? previous : throw new ArgumentException("A previous access cache MAC key is too short.", nameof(previousKeys))).ToArray();
    }

    /// <summary>Derives the MAC key from the host's secret-encryption key material (<c>LARI_ENCRYPTION_KEY</c>).</summary>
    public static byte[] DeriveKey(string secret)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(secret);
        return HKDF.DeriveKey(HashAlgorithmName.SHA256, Encoding.UTF8.GetBytes(secret), 32, info: KeyInfo);
    }

    /// <summary>Seals the effective access of a user, bound to the tenant, the user and the epoch.</summary>
    public string Seal(string tenantId, string userKey, long epoch, EffectiveAccess access)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(access);
        var mac = Mac(_key, tenantId, userKey, epoch, payload);
        return Version + epoch.ToString(System.Globalization.CultureInfo.InvariantCulture) + "." + ToBase64Url(mac) + "." + ToBase64Url(payload);
    }

    /// <summary>The access, or null when the value is malformed, fails its MAC or does not match the tenant and user asked for (<paramref name="tampered"/> is then true), or was written under another epoch (stale: <paramref name="tampered"/> is false).</summary>
    public EffectiveAccess? TryOpen(string tenantId, string userKey, long epoch, string value, out bool tampered)
    {
        tampered = true;
        try
        {
            if (!value.StartsWith(Version, StringComparison.Ordinal))
            {
                return null;
            }

            var parts = value[Version.Length..].Split('.');
            if (parts.Length != 3 || !long.TryParse(parts[0], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var valueEpoch))
            {
                return null;
            }

            if (valueEpoch != epoch)
            {
                // Written under an older epoch: the tenant changed since. Stale, not forged.
                tampered = false;
                return null;
            }

            var mac = FromBase64Url(parts[1]);
            var payload = FromBase64Url(parts[2]);
            if (!VerifiesUnderAnyKey(mac, tenantId, userKey, epoch, payload))
            {
                return null;
            }

            var access = JsonSerializer.Deserialize<EffectiveAccess>(payload);
            if (access is null
                || access.ProfileIds is null || access.Profiles is null || access.Roles is null || access.Permissions is null
                || !string.Equals(access.TenantId, tenantId, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            tampered = false;
            return access;
        }
        catch (Exception exception) when (exception is FormatException or JsonException or ArgumentException)
        {
            return null;
        }
    }

    // Every configured key is checked, without an early exit, so the time taken does not say which key a value verified under.
    private bool VerifiesUnderAnyKey(byte[] mac, string tenantId, string userKey, long epoch, byte[] payload)
    {
        var verified = CryptographicOperations.FixedTimeEquals(mac, Mac(_key, tenantId, userKey, epoch, payload));
        foreach (var previous in _previousKeys)
        {
            verified |= CryptographicOperations.FixedTimeEquals(mac, Mac(previous, tenantId, userKey, epoch, payload));
        }

        return verified;
    }

    private static byte[] Mac(byte[] key, string tenantId, string userKey, long epoch, byte[] payload)
    {
        using var hmac = new HMACSHA256(key);
        Append(hmac, MacContext);
        Append(hmac, Encoding.UTF8.GetBytes(tenantId));
        Append(hmac, Encoding.UTF8.GetBytes(userKey));
        Append(hmac, BitConverter.GetBytes(epoch));
        Append(hmac, payload);
        hmac.TransformFinalBlock([], 0, 0);
        return hmac.Hash!;

        static void Append(HMACSHA256 hmac, byte[] bytes)
        {
            var length = BitConverter.GetBytes(bytes.Length);
            hmac.TransformBlock(length, 0, length.Length, null, 0);
            hmac.TransformBlock(bytes, 0, bytes.Length, null, 0);
        }
    }

    private static string ToBase64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] FromBase64Url(string text)
    {
        var padded = text.Replace('-', '+').Replace('_', '/');
        padded = padded.PadRight(padded.Length + ((4 - (padded.Length % 4)) % 4), '=');
        return Convert.FromBase64String(padded);
    }
}

/// <summary>
/// The shared layer of a host that asked for <c>Lari:Access:Cache:Mode=process</c>: it keeps the tenant epochs in this process and stores
/// no values, so the in-process layer is the whole cache and an invalidation is synchronous. Correct on one node only.
/// </summary>
public sealed class ProcessAccessCacheBackend : IAccessCacheBackend
{
    private readonly ConcurrentDictionary<string, long> _epochs = new(StringComparer.Ordinal);

    /// <inheritdoc />
    public bool IsInvalidationFeedHealthy => true;

    /// <inheritdoc />
    public event Action<AccessInvalidationNotice>? Invalidated;

    /// <inheritdoc />
    public ValueTask<AccessCacheRead> ReadAsync(string tenantId, string userId, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(new AccessCacheRead(_epochs.GetValueOrDefault(tenantId), null));

    /// <inheritdoc />
    public ValueTask<AccessCacheWriteOutcome> WriteAsync(
        string tenantId, string userId, long expectedEpoch, string value, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(
            _epochs.GetValueOrDefault(tenantId) == expectedEpoch ? AccessCacheWriteOutcome.Stored : AccessCacheWriteOutcome.EpochChanged);

    /// <inheritdoc />
    public ValueTask<long> BumpAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        var epoch = _epochs.AddOrUpdate(tenantId, 1, static (_, current) => current + 1);
        Invalidated?.Invoke(new AccessInvalidationNotice(tenantId, epoch));
        return ValueTask.FromResult(epoch);
    }
}
