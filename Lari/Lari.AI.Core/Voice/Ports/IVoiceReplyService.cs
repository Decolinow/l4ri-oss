using Lari.AI.Core.Voice.Domain;

namespace Lari.AI.Core.Voice.Ports;

/// <summary>
/// Reads a reply aloud for any channel: removes what is not spoken, splits it into sentences and synthesizes them in order,
/// recording cost and audit.
/// </summary>
public interface IVoiceReplyService
{
    /// <summary>
    /// The spoken sentences in order, each as soon as it is ready. Cancelling or leaving the enumeration stops the synthesis,
    /// which is how a reply is interrupted. A reply with nothing to speak yields nothing.
    /// </summary>
    /// <exception cref="VoiceRefusedException">The user has no voice minutes left or the engine is unavailable.</exception>
    IAsyncEnumerable<VoiceReplySegment> SynthesizeAsync(VoiceReplyRequest request, CancellationToken cancellationToken = default);
}
