namespace Lari.AI.Core.Runs.Ports;

/// <summary>
/// Recognizes whether a model-call failure was the provider rejecting the
/// assembled prompt for exceeding the model's context window (as opposed to
/// an unrelated failure — auth, rate limit, network, etc.). Provider
/// packages may register a detector that matches their own status code and
/// error-body shape; a conservative substring-matching fallback is always
/// available.
/// </summary>
public interface IContextLengthExceededDetector
{
    /// <summary>
    /// Whether the exception reports that the request was longer than the model's context window.
    /// </summary>
    bool IsContextLengthExceeded(Exception exception);
}
