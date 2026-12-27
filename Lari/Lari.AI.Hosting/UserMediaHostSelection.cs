using Microsoft.Extensions.Configuration;

namespace Lari.AI.Hosting;

/// <summary>
/// Decides whether the host registers the per-user media store (<c>Lari:UserMedia:Enabled</c>: <c>true</c>, <c>false</c> or <c>auto</c>, the default).
/// <c>auto</c> turns it on, except for a replicated host (<c>Lari:Deployment:MultiReplica</c>) whose persistence provider has no durable,
/// shared media index (everything but MongoDB and PostgreSQL): with an in-memory index a restart would orphan the stored bytes and each replica would
/// see only the media stored through itself. An explicit <c>true</c> overrides that, for an operator who accepts it. When the store is off,
/// every <c>api/lari/media</c> route answers 404 <c>user_media_not_configured</c>.
/// </summary>
public static class UserMediaHostSelection
{
    /// <summary>The configuration key of the switch.</summary>
    public const string EnabledKey = "Lari:UserMedia:Enabled";

    /// <summary>Whether the host registers the store; a value that is not <c>true</c>, <c>false</c> or <c>auto</c> fails with a message naming the key.</summary>
    public static bool IsEnabled(IConfiguration configuration, CoreApiPersistence provider)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var raw = configuration[EnabledKey]?.Trim();
        if (string.IsNullOrEmpty(raw) || raw.Equals("auto", StringComparison.OrdinalIgnoreCase))
        {
            return !ReplicatedModeOptions.FromConfiguration(configuration).MultiReplica || provider is CoreApiPersistence.Mongo or CoreApiPersistence.PostgreSql;
        }

        return bool.TryParse(raw, out var enabled)
            ? enabled
            : throw new InvalidOperationException($"{EnabledKey} '{raw}' is not valid. Allowed values: true, false, auto.");
    }
}
