namespace Lari.AI.Core.Guardrails.Ports;

/// <summary>
/// A local prompt-injection classifier. Its answer is only a signal: it sends the judge to read the text and marks retrieved content
/// as untrusted, and never withholds or redacts by itself.
/// </summary>
public interface IInjectionClassifier
{
    /// <summary>False when the classifier cannot run at all, for instance without its model file; it is then not asked.</summary>
    bool IsAvailable => true;

    /// <summary>How likely <paramref name="text"/> carries a prompt injection, from 0 to 1. A model may read only the start of a long text.</summary>
    ValueTask<double> ScoreAsync(string text, CancellationToken cancellationToken = default);
}
