using Lari.AI.Runtime.Modules.Application;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using System.Security.Cryptography;
using System.Text;

namespace Lari.AI.Runtime.Providers.Application;

/// <summary>
/// The built chat clients of <see cref="TenantAwareChatClientProvider"/>: a bounded least-recently-used set per tenant,
/// keyed by module and a fingerprint of the effective module configuration. An evicted client that is
/// <see cref="IDisposable"/> is retired to a <see cref="RetiredResourceReaper"/> and disposed after its grace period, once, so a run that still uses it is not cut off (a Bedrock client holds two AWS SDK clients), so a tenant that keeps changing its
/// configuration or its agents' options cannot grow the process without bound.
/// </summary>
internal sealed class TenantChatClientCache(int capacityPerTenant, TimeSpan? retireGrace = null, TimeProvider? clock = null, ILogger? logger = null) : IAsyncDisposable, IDisposable
{
    private readonly RetiredResourceReaper _reaper = new(retireGrace, clock, logger);

    internal const int DefaultCapacityPerTenant = 256;

    private readonly object _gate = new();
    private readonly Dictionary<string, TenantEntries> _tenants = new(StringComparer.Ordinal);

    private sealed class TenantEntries
    {
        public readonly Dictionary<(string Module, string Fingerprint), LinkedListNode<Entry>> Index = new();
        public readonly LinkedList<Entry> Recent = new();
    }

    private sealed record Entry((string Module, string Fingerprint) Key, IChatClient Client);

    /// <summary>The client for the key, marked as just used; null when there is none.</summary>
    public IChatClient? TryGet(string tenantId, string module, string fingerprint)
    {
        lock (_gate)
        {
            if (!_tenants.TryGetValue(tenantId, out var tenant) || !tenant.Index.TryGetValue((module, fingerprint), out var node))
            {
                return null;
            }

            tenant.Recent.Remove(node);
            tenant.Recent.AddFirst(node);
            return node.Value.Client;
        }
    }

    /// <summary>
    /// Stores <paramref name="client"/>, or, when a concurrent call stored one for the key first, disposes
    /// <paramref name="client"/> and returns that one. Evicts the least recently used clients beyond the capacity.
    /// </summary>
    public IChatClient GetOrAdd(string tenantId, string module, string fingerprint, IChatClient client)
    {
        List<IChatClient>? evicted = null;
        IChatClient? lost = null;
        IChatClient result;
        lock (_gate)
        {
            if (!_tenants.TryGetValue(tenantId, out var tenant))
            {
                tenant = new TenantEntries();
                _tenants[tenantId] = tenant;
            }

            var key = (module, fingerprint);
            if (tenant.Index.TryGetValue(key, out var existing))
            {
                tenant.Recent.Remove(existing);
                tenant.Recent.AddFirst(existing);
                result = existing.Value.Client;
                lost = ReferenceEquals(result, client) ? null : client;
            }
            else
            {
                tenant.Index[key] = tenant.Recent.AddFirst(new Entry(key, client));
                result = client;
                while (tenant.Index.Count > capacityPerTenant && tenant.Recent.Last is { } last)
                {
                    tenant.Recent.RemoveLast();
                    tenant.Index.Remove(last.Value.Key);
                    (evicted ??= []).Add(last.Value.Client);
                }
            }
        }

        if (lost is not null)
        {
            // Never served to a caller, so there is nothing to wait for.
            _reaper.Discard(new ResourceSlot(lost));
        }

        if (evicted is not null)
        {
            foreach (var old in evicted)
            {
                _reaper.Retire(new ResourceSlot(old));
            }
        }

        return result;
    }

    /// <summary>Disposes every cached and every retired client, waiting for it (host shutdown). Idempotent.</summary>
    public async ValueTask DisposeAsync()
    {
        List<IChatClient> all;
        lock (_gate)
        {
            all = [.. _tenants.Values.SelectMany(tenant => tenant.Recent.Select(entry => entry.Client))];
            _tenants.Clear();
        }

        foreach (var client in all)
        {
            _reaper.Retire(new ResourceSlot(client));
        }

        await _reaper.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>Synchronous form of <see cref="DisposeAsync"/>.</summary>
    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    /// <summary>Waits for the disposals that are running now (for tests).</summary>
    internal Task SettleAsync() => _reaper.SettleAsync();

    internal int Count(string tenantId)
    {
        lock (_gate) return _tenants.TryGetValue(tenantId, out var tenant) ? tenant.Index.Count : 0;
    }

    /// <summary>
    /// A hash of the effective module configuration (host over tenant over default, with the agent's applied values), so
    /// a rotated key or a changed ceiling builds a new client and only identical configurations share one. Secrets are
    /// hashed, never stored.
    /// </summary>
    public static string Fingerprint(IReadOnlyDictionary<string, string> effective)
    {
        var text = new StringBuilder();
        foreach (var pair in effective.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
        {
            text.Append(pair.Key.ToLowerInvariant()).Append('\u0001').Append(pair.Value).Append('\u0002');
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }
}
