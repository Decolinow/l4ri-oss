namespace Lari.AI.Documents;

/// <summary>When <see cref="DocumentParsingProvider"/> asks the fallback reader for an image the local OCR engine read poorly.</summary>
public sealed class DocumentOcrOptions
{
    /// <summary>A local reading below this confidence (0 to 1) is poor, and a line read below it is listed in a warning. An empty or failed reading is always poor. Default 0.65.</summary>
    public float MinConfidence { get; set; } = 0.65f;

    /// <summary>Images smaller than this are not sent to the fallback reader (icons, rules, small logos). Default 8192 bytes.</summary>
    public int MinFallbackImageBytes { get; set; } = 8 * 1024;

    /// <summary>Most images of one document sent to the fallback reader. Default 10.</summary>
    public int MaxFallbackImages { get; set; } = 10;
}
