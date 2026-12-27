using Lari.AI.Core.ChannelSettings;

namespace Lari.AI.Channels.WhatsApp.Configuration;

/// <summary>Process-local <see cref="IWhatsAppSettingsStore"/> for a host without a database; lost on restart.</summary>
public sealed class InMemoryWhatsAppSettingsStore : IWhatsAppSettingsStore
{
    private readonly Dictionary<string, WhatsAppTenantSettings> _settings = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();

    /// <inheritdoc />
    public ValueTask<WhatsAppTenantSettings?> GetAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            return ValueTask.FromResult(_settings.GetValueOrDefault(tenantId));
        }
    }

    /// <inheritdoc />
    public ValueTask<WhatsAppTenantSettings?> FindByPhoneNumberIdAsync(string phoneNumberId, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            return ValueTask.FromResult(_settings.Values.FirstOrDefault(value => value.PhoneNumberId == phoneNumberId));
        }
    }

    /// <inheritdoc />
    public ValueTask<bool> TrySaveAsync(WhatsAppTenantSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        lock (_gate)
        {
            if (settings.PhoneNumberId is { } phone
                && _settings.Values.Any(value => value.TenantId != settings.TenantId && value.PhoneNumberId == phone))
            {
                return ValueTask.FromResult(false);
            }

            _settings[settings.TenantId] = settings;
            return ValueTask.FromResult(true);
        }
    }
}
