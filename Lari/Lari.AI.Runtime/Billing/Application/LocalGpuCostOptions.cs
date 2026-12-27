using System.Globalization;
using Microsoft.Extensions.Configuration;

namespace Lari.AI.Runtime.Billing.Application;

/// <summary>
/// What an hour of the operator's own graphics card costs, read from <c>Lari:Billing:LocalGpu</c>: the energy it draws plus the wear
/// of the card. The defaults are estimates for a consumer card of the 16 GB class and are meant to be replaced with the operator's
/// own figures. A value that cannot be read stops the host at startup.
/// </summary>
/// <param name="PowerWatts">Power drawn by the whole machine while it generates (<c>PowerWatts</c>, default 450).</param>
/// <param name="EnergyPricePerKwh">Price of one kilowatt-hour (<c>EnergyPricePerKwh</c>, default 0.18 US dollars).</param>
/// <param name="CardPrice">What the card cost (<c>CardPrice</c>, default 1200 US dollars).</param>
/// <param name="LifetimeHours">Hours of work the card is written off over (<c>LifetimeHours</c>, default 10000).</param>
public sealed record LocalGpuCostOptions(
    decimal PowerWatts = 450m,
    decimal EnergyPricePerKwh = 0.18m,
    decimal CardPrice = 1200m,
    decimal LifetimeHours = 10_000m)
{
    /// <summary>Configuration section name.</summary>
    public const string SectionName = "Lari:Billing:LocalGpu";

    /// <summary>Energy plus depreciation for one hour, in US dollars: 0.201 with the defaults.</summary>
    public decimal HourlyCost => PowerWatts / 1000m * EnergyPricePerKwh + CardPrice / LifetimeHours;

    /// <summary>Binds the <c>Lari:Billing:LocalGpu</c> section; a missing key keeps its default.</summary>
    public static LocalGpuCostOptions FromConfiguration(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var section = configuration.GetSection(SectionName);
        var defaults = new LocalGpuCostOptions();
        var options = new LocalGpuCostOptions(
            Read(section, "PowerWatts", defaults.PowerWatts),
            Read(section, "EnergyPricePerKwh", defaults.EnergyPricePerKwh),
            Read(section, "CardPrice", defaults.CardPrice),
            Read(section, "LifetimeHours", defaults.LifetimeHours));
        return options.LifetimeHours > 0
            ? options
            : throw new InvalidOperationException($"{SectionName}:LifetimeHours must be greater than zero.");
    }

    private static decimal Read(IConfigurationSection section, string key, decimal fallback)
    {
        var text = section[key];
        if (text is null)
        {
            return fallback;
        }

        return decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && value is >= 0 and <= 1_000_000_000m
            ? value
            : throw new InvalidOperationException($"{SectionName}:{key} must be a number of zero or more.");
    }
}
