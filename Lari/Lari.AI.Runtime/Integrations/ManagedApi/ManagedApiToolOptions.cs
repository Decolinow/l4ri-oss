using Microsoft.Extensions.Configuration;

namespace Lari.AI.Runtime.Integrations.ManagedApi;

/// <summary>
/// Limits of the managed API tools (<c>Lari:Runtime:ApiTools</c>). The response limit protects the host's memory; a response
/// over it is returned up to the limit and marked <c>truncated</c> in the result, never cut silently.
/// </summary>
public sealed class ManagedApiToolOptions
{
    /// <summary>Configuration section name.</summary>
    public const string ConfigurationSection = "Lari:Runtime:ApiTools";

    /// <summary>The default for <see cref="MaxResponseBytes"/>: 4 MiB.</summary>
    public const int DefaultMaxResponseBytes = 4 * 1024 * 1024;

    /// <summary>The most bytes of one API tool response the host reads (1 KiB to 256 MiB).</summary>
    public int MaxResponseBytes { get; set; } = DefaultMaxResponseBytes;

    /// <summary>Reads the options from <c>Lari:Runtime:ApiTools</c>; a value outside its range keeps the default.</summary>
    public static ManagedApiToolOptions Read(IConfiguration? configuration)
    {
        var options = new ManagedApiToolOptions();
        if (configuration is not null
            && int.TryParse(configuration.GetSection(ConfigurationSection)["MaxResponseBytes"], out var bytes)
            && bytes is >= 1024 and <= 256 * 1024 * 1024)
        {
            options.MaxResponseBytes = bytes;
        }

        return options;
    }
}
