using Lari.AI.Core.Generation.Download;
using Lari.AI.Providers.Fal.Configuration;

namespace Lari.AI.Providers.Fal.Download;

internal static class FalDownloadPolicy
{
    public static SafeMediaDownloadPolicy From(FalOptions options)
        => new("fal", options.DownloadHostAllowlist, options.MaxDownloadBytes);
}
