using Lari.AI.Social.Application;

namespace Lari.AI.Social.YouTube.Infrastructure;

internal static class YouTubePlatformMetadata
{
    public static bool HasSelectedAccount(IReadOnlyDictionary<string, string>? metadata)
        => PlatformMetadataReader.GetAccountId(metadata) is not null;
}
