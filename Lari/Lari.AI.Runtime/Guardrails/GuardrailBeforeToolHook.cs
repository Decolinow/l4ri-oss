using Lari.AI.Core.Guardrails.Domain;
using Lari.AI.Core.Guardrails.Ports;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;

namespace Lari.AI.Runtime.Guardrails;

/// <summary>
/// The tool-call stage, on the before-tool hook of the pipeline: a block refuses the call, and a review or a redaction sends it to a
/// person, because a hook cannot change the arguments. A redaction asked for personal data alone lets the call go on: addresses and
/// document numbers are what many tools work with. Set the personal-data verdict to review or block to stop such calls too.
/// </summary>
public sealed class GuardrailBeforeToolHook(IGuardrailEvaluator evaluator) : IBeforeToolHook
{
    /// <inheritdoc />
    public string Name => "guardrails";

    /// <inheritdoc />
    public TimeSpan? Timeout => TimeSpan.FromSeconds(60);

    /// <inheritdoc />
    public bool AppliesTo(ToolDescriptor tool) => true;

    /// <inheritdoc />
    public async ValueTask<BeforeToolHookDecision> EvaluateAsync(BeforeToolHookContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        var invocation = context.Invocation;
        var decision = await evaluator.EvaluateAsync(
            new GuardrailRequest(GuardrailStage.ToolCall, invocation.Arguments, invocation.TenantId)
            {
                AgentId = context.Agent?.Id.Value.ToString(),
                UserId = invocation.UserId,
                RunId = invocation.RunId.Value,
                ToolName = invocation.ToolName,
            },
            cancellationToken).ConfigureAwait(false);
        var codes = string.Join(", ", decision.ReasonCodes);
        return decision.Verdict switch
        {
            GuardrailVerdict.Block => BeforeToolHookDecision.Deny($"guardrail: {codes}"),
            GuardrailVerdict.Review => BeforeToolHookDecision.RequireApproval($"guardrail: {codes}"),
            GuardrailVerdict.Redact when decision.Findings.Any(finding =>
                finding.Verdict == GuardrailVerdict.Redact && !finding.Code.StartsWith("pii.", StringComparison.Ordinal))
                => BeforeToolHookDecision.RequireApproval($"guardrail: {codes}"),
            _ => BeforeToolHookDecision.Allow,
        };
    }
}
