using Lari.AI.Core.Guardrails.Domain;
using Lari.AI.Core.Guardrails.Ports;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Guardrails;

/// <summary>
/// What a candidate policy (<see cref="GuardrailPolicy.Shadow"/>) would conclude, from the fixed floor and the local checks only: it
/// sends nothing anywhere, costs no model call and changes nothing.
/// </summary>
internal static class GuardrailShadowEvaluation
{
    /// <summary>The verdict of the candidate, or <c>null</c> when it could not be computed.</summary>
    public static async ValueTask<GuardrailVerdict?> EvaluateAsync(
        IReadOnlyList<IGuardrailCheck> checks, GuardrailRequest request, GuardrailPolicy candidate, ILogger logger,
        CancellationToken cancellationToken)
    {
        if (candidate.Mode == GuardrailMode.Off)
        {
            return GuardrailVerdict.Pass;
        }

        try
        {
            var read = request with { Content = GuardrailAllowedPhrases.Mask(request.Content, candidate.AllowedPhrases) };
            var findings = await GuardrailFloor.CheckAsync(read, candidate, cancellationToken).ConfigureAwait(false);
            if (candidate.Evaluates(request.Stage))
            {
                foreach (var check in checks)
                {
                    var settings = check.Layer == GuardrailLayer.Deterministic ? candidate.Deterministic : candidate.Heuristic;
                    if (!settings.Enabled)
                    {
                        continue;
                    }

                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    if (settings.Timeout > TimeSpan.Zero)
                    {
                        timeout.CancelAfter(settings.Timeout);
                    }

                    findings.AddRange(await check.CheckAsync(read, candidate, timeout.Token).AsTask()
                        .WaitAsync(timeout.Token).ConfigureAwait(false));
                }
            }

            return findings.Count == 0 ? GuardrailVerdict.Pass : findings.Max(finding => finding.Verdict);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("The shadow guardrail policy could not be evaluated ({ErrorType}).", exception.GetType().Name);
            return null;
        }
    }
}
