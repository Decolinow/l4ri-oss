using System.Security.Cryptography;
using System.Text;
using Lari.AI.Runtime.Modules.Application;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Providers.Application;

/// <summary>
/// Keeps the client built for a (tenant, module) pair until the resolved configuration changes. The configuration
/// is compared through a SHA-256 fingerprint that lives only in memory, because it is derived from secret values.
/// A replaced client that is <see cref="IDisposable"/> or <see cref="IAsyncDisposable"/> is disposed once, after the retire
/// grace period (a call may still be using it); all clients are disposed at host shutdown (<see cref="DisposeAsync"/>).
/// </summary>
internal sealed class TenantModuleClientCache<TClient> : IAsyncDisposable, IDisposable
    where TClient : class
{
    private readonly object _gate = new();
    private readonly Dictionary<(string TenantId, string ModuleName), (string Fingerprint, ResourceSlot Slot)> _entries = [];
    private readonly RetiredResourceReaper _reaper;
    private bool _disposed;

    public TenantModuleClientCache(TimeSpan? retireGrace = null, TimeProvider? clock = null, ILogger? logger = null)
        => _reaper = new RetiredResourceReaper(retireGrace, clock, logger);

    /// <summary>Number of replaced clients waiting for disposal (for tests).</summary>
    internal int RetiredCount => _reaper.RetiredCount;

    /// <summary>Synchronous form of <see cref="DisposeAsync"/>.</summary>
    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    /// <summary>Waits for the disposals that are running now (for tests).</summary>
    internal Task SettleAsync() => _reaper.SettleAsync();

    /// <summary>Runs the disposal of the retired clients that are due (for tests).</summary>
    internal void Sweep() => _reaper.Sweep();

    public TClient GetOrCreate(
        string tenantId,
        string moduleName,
        IReadOnlyDictionary<string, string> config,
        Func<TClient> create)
    {
        var fingerprint = Fingerprint(config);
        var key = (tenantId, moduleName);
        lock (_gate)
        {
            if (_entries.TryGetValue(key, out var existing) && existing.Fingerprint == fingerprint)
            {
                return (TClient)existing.Slot.Value;
            }
        }

        // Built outside the lock: a factory may be slow and must not block the other tenants.
        var built = new ResourceSlot(create());
        ResourceSlot? replaced;
        ResourceSlot winner;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var found = _entries.TryGetValue(key, out var existing);
            if (found && existing.Fingerprint == fingerprint)
            {
                winner = existing.Slot;
                replaced = built;
            }
            else
            {
                winner = built;
                replaced = found ? existing.Slot : null;
                _entries[key] = (fingerprint, built);
            }
        }

        if (ReferenceEquals(replaced, built))
        {
            _reaper.Discard(built);
        }
        else if (replaced is not null)
        {
            _reaper.Retire(replaced);
        }

        return (TClient)winner.Value;
    }

    /// <summary>Disposes every client this cache built, served or retired, and waits for it. Idempotent.</summary>
    public async ValueTask DisposeAsync()
    {
        List<ResourceSlot> served;
        lock (_gate)
        {
            _disposed = true;
            served = [.. _entries.Values.Select(entry => entry.Slot)];
            _entries.Clear();
        }

        foreach (var slot in served)
        {
            _reaper.Retire(slot);
        }

        await _reaper.DisposeAsync().ConfigureAwait(false);
    }

    internal static string Fingerprint(IReadOnlyDictionary<string, string> config)
    {
        var builder = new StringBuilder();
        foreach (var pair in config.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase))
        {
            builder.Append(pair.Key).Append('=').Append(pair.Value).Append('\n');
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())));
    }
}
