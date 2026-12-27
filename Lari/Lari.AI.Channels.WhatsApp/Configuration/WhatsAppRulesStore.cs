using System.Collections.Concurrent;
using Lari.AI.Core.ChannelSettings;

namespace Lari.AI.Channels.WhatsApp.Configuration;

/// <summary>Process-local <see cref="IWhatsAppRulesStore"/> for a host without a database; lost on restart.</summary>
public sealed class InMemoryWhatsAppRulesStore : IWhatsAppRulesStore
{
    private readonly ConcurrentDictionary<string, WhatsAppRules> _rules = new(StringComparer.Ordinal);

    /// <inheritdoc />
    public ValueTask<WhatsAppRules?> GetAsync(string tenantId, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(_rules.GetValueOrDefault(tenantId));

    /// <inheritdoc />
    public ValueTask SaveAsync(WhatsAppRules rules, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(rules);
        _rules[rules.TenantId] = rules;
        return ValueTask.CompletedTask;
    }
}
