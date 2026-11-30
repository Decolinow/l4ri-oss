using System.Text.Json;
using Lari.AI.Core.Generation.Domain;
using Lari.AI.Core.Generation.Ports;

namespace Lari.Samples.AvatarStudio;

/// <summary>A record that a speaker agreed to have their voice cloned.</summary>
/// <param name="Speaker">Who the voice belongs to.</param>
/// <param name="Purpose">What the clone may be used for.</param>
/// <param name="Date">The day the consent was given.</param>
/// <param name="Scope">What the speaker agreed to; must include <c>voice-cloning</c>.</param>
/// <param name="ExpiresOn">The last day the consent is valid, or null when it does not expire.</param>
public sealed record ConsentRecord(string Speaker, string Purpose, DateOnly Date, IReadOnlyList<string> Scope, DateOnly? ExpiresOn);

/// <summary>The outcome of checking a consent record.</summary>
/// <param name="Allowed">True when cloning may go ahead.</param>
/// <param name="Reason">A short reason (accepted or why it was refused). It never holds the file content.</param>
/// <param name="Record">The parsed record when it was accepted.</param>
public sealed record ConsentDecision(bool Allowed, string Reason, ConsentRecord? Record);

/// <summary>
/// The consent gate for voice cloning. <b>This is the example's own code</b>: the Core contract (<c>IVoiceCloningClient</c>)
/// describes the reference recording as consented but neither collects nor checks consent, so a host or product must. The gate
/// reads a record, validates it and refuses to hand the provider anything unless it is valid: a refusal makes no provider call.
/// </summary>
/// <remarks>
/// A file check is a minimum, not legal compliance. A real product also needs to verify who the speaker is, keep the record
/// with the recording, honour withdrawal and delete the voice (<c>ListProfilesAsync</c> shows what the provider holds) under
/// its own retention policy.
/// </remarks>
public static class ConsentGate
{
    /// <summary>The scope value a record must contain.</summary>
    public const string RequiredScope = "voice-cloning";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>Checks the record in <paramref name="path"/> as of <paramref name="today"/>.</summary>
    /// <param name="path">The consent file, or null when none was supplied.</param>
    /// <param name="today">The day to check expiry and a future date against (injected so a run is deterministic).</param>
    public static ConsentDecision Evaluate(string? path, DateOnly today)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return new ConsentDecision(false, "no consent record was supplied", null);
        }

        if (!File.Exists(path))
        {
            return new ConsentDecision(false, "the consent record file does not exist", null);
        }

        ConsentRecord? record;
        try
        {
            record = JsonSerializer.Deserialize<ConsentRecord>(File.ReadAllText(path), Json);
        }
        catch (JsonException)
        {
            return new ConsentDecision(false, "the consent record is not valid JSON of the expected shape", null);
        }

        if (record is null || string.IsNullOrWhiteSpace(record.Speaker))
        {
            return new ConsentDecision(false, "the consent record names no speaker", null);
        }

        if (string.IsNullOrWhiteSpace(record.Purpose))
        {
            return new ConsentDecision(false, "the consent record states no purpose", null);
        }

        if (record.Scope is null || !record.Scope.Contains(RequiredScope, StringComparer.OrdinalIgnoreCase))
        {
            return new ConsentDecision(false, $"the consent record does not cover '{RequiredScope}'", null);
        }

        if (record.Date > today)
        {
            return new ConsentDecision(false, "the consent record is dated in the future", null);
        }

        if (record.ExpiresOn is { } expires && expires < today)
        {
            return new ConsentDecision(false, "the consent record has expired", null);
        }

        return new ConsentDecision(true, "the consent record is valid", record);
    }

    /// <summary>
    /// Clones a voice only when <paramref name="decision"/> allows it. A refused decision returns <c>null</c> and the client
    /// is never called.
    /// </summary>
    public static async Task<VoiceCloningResult?> CloneIfConsentedAsync(
        IVoiceCloningClient client,
        ConsentDecision decision,
        VoiceCloningRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(decision);
        if (!decision.Allowed)
        {
            return null;
        }

        return await client.CloneAsync(request, cancellationToken).ConfigureAwait(false);
    }
}
