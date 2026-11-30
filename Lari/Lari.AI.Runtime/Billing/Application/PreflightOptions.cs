using System.Globalization;
using Microsoft.Extensions.Configuration;

namespace Lari.AI.Runtime.Billing.Application;

/// <summary>
/// The assumptions of the pre-flight estimate (<c>Lari:Billing:Preflight</c>, environment <c>Lari__Billing__Preflight__*</c>). A definition has no
/// session, so the history and the user turn of the next call are configured figures, not measurements; the admin screen says so. A value outside
/// 0 to 1,000,000 is a configuration error that stops the host at startup, with the key in the message.
/// </summary>
public sealed class PreflightOptions
{
    /// <summary>Configuration section name.</summary>
    public const string ConfigurationSection = "Lari:Billing:Preflight";

    /// <summary>Tokens of the built-in tools every agent gets besides its own (default 400).</summary>
    public int BuiltInToolTokens { get; set; } = 400;

    /// <summary>Tokens of the conversation history an average next call carries (default 1,500).</summary>
    public int TypicalHistoryTokens { get; set; } = 1_500;

    /// <summary>Tokens of the user turn of an average next call (default 300).</summary>
    public int TypicalUserTurnTokens { get; set; } = 300;

    /// <summary>
    /// Binds the <c>Lari:Billing:Preflight</c> section and validates it; the defaults when the configuration is <c>null</c>.
    /// </summary>
    public static PreflightOptions FromConfiguration(IConfiguration? configuration)
    {
        var options = new PreflightOptions();
        if (configuration is not null)
        {
            options.BuiltInToolTokens = Read(configuration, nameof(BuiltInToolTokens), options.BuiltInToolTokens);
            options.TypicalHistoryTokens = Read(configuration, nameof(TypicalHistoryTokens), options.TypicalHistoryTokens);
            options.TypicalUserTurnTokens = Read(configuration, nameof(TypicalUserTurnTokens), options.TypicalUserTurnTokens);
        }

        return options.Validate();
    }

    /// <summary>Throws when a value is outside its range; returns the options.</summary>
    public PreflightOptions Validate()
    {
        Range(nameof(BuiltInToolTokens), BuiltInToolTokens);
        Range(nameof(TypicalHistoryTokens), TypicalHistoryTokens);
        Range(nameof(TypicalUserTurnTokens), TypicalUserTurnTokens);
        return this;
    }

    private static void Range(string key, int value)
    {
        if (value is < 0 or > 1_000_000)
        {
            throw new InvalidOperationException($"{ConfigurationSection}:{key} must be between 0 and 1000000, but is {value}.");
        }
    }

    private static int Read(IConfiguration configuration, string key, int fallback)
    {
        var text = configuration[$"{ConfigurationSection}:{key}"];
        if (string.IsNullOrWhiteSpace(text))
        {
            return fallback;
        }

        if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
        {
            throw new InvalidOperationException($"{ConfigurationSection}:{key} must be a whole number, but is '{text}'.");
        }

        return value;
    }
}
