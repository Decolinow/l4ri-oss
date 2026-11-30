namespace Lari.AI.Providers.GoogleGemini.Http;

/// <summary>Recognises the finish reasons and block reasons with which the service reports a safety refusal.</summary>
internal static class GeminiSafety
{
    private static readonly string[] Markers = ["SAFETY", "PROHIBITED", "BLOCK", "SPII", "RECITATION", "CENSOR"];

    /// <summary>True when <paramref name="reason"/> names a safety or policy refusal (case-insensitive).</summary>
    public static bool MentionsSafety(string? reason)
        => !string.IsNullOrWhiteSpace(reason)
            && Markers.Any(marker => reason.Contains(marker, StringComparison.OrdinalIgnoreCase));
}
