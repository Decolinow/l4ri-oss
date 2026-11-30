using Lari.AI.Core.Generation.Download;
using Lari.AI.Providers.HeyGen.Configuration;

namespace Lari.AI.Providers.HeyGen.Download;

internal static class HeyGenDownloadPolicy
{
    public static SafeMediaDownloadPolicy From(HeyGenOptions options)
        => new("HeyGen", options.DownloadHostAllowlist, options.MaxDownloadBytes);
}
