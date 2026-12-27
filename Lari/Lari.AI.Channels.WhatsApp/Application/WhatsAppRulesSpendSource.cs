using Lari.AI.Channels.Domain;
using Lari.AI.Core.ChannelSettings;

namespace Lari.AI.Channels.WhatsApp.Application;

/// <summary>The spend limits saved on screen, as the spend guard reads them.</summary>
public sealed class WhatsAppRulesSpendSource(IWhatsAppRulesStore store) : IWhatsAppSpendSettingsSource
{
    /// <inheritdoc />
    public async ValueTask<WhatsAppSpendSettings> GetAsync(string tenantId, CancellationToken cancellationToken)
    {
        if (await store.GetAsync(tenantId, cancellationToken) is not { } rules)
        {
            return new WhatsAppSpendSettings();
        }

        return new WhatsAppSpendSettings
        {
            MonthlyCap = rules.MonthlyCap,
            WarningRatio = rules.WarningPercent / 100m,
            FreeServiceMessages = rules.FreeServiceMessages,
            Prices = new ChannelPriceTable(
                ChannelPriceTable.EstimatedBrl.Currency,
                new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase)
                {
                    [ChannelPricingCategories.Service] = rules.ServicePrice,
                    [ChannelPricingCategories.Utility] = rules.UtilityPrice,
                    [ChannelPricingCategories.Authentication] = rules.AuthenticationPrice,
                    [ChannelPricingCategories.Marketing] = rules.MarketingPrice
                })
        };
    }
}
