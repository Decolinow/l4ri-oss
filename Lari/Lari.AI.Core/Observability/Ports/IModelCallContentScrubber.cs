namespace Lari.AI.Core.Observability.Ports;

/// <summary>
/// Masks secrets and personal data in free text before it is attached to a model-call span. The host supplies it from its
/// redaction pipeline (the reference API uses the log redactor). Span content capture
/// (<c>Lari:Observability:CaptureContent</c>) records nothing when no scrubber is registered: content is never attached raw.
/// </summary>
public interface IModelCallContentScrubber
{
    /// <summary>Returns the text with the sensitive parts removed or masked.</summary>
    string Scrub(string text);
}
