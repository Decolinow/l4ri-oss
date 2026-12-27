using Lari.AI.Core.Guardrails.Domain;
using Lari.AI.Core.Guardrails.Ports;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Guardrails;

/// <summary>
/// Policies from configuration: <c>Lari:Guardrails</c>, with <c>Tenants:{tenantId}</c> and then <c>Agents:{agentId}</c> written over it.
/// A list of an override is added to the list below it. Without the section the mode is off.
/// </summary>
public sealed class ConfigurationGuardrailPolicyProvider(IConfiguration configuration) : IGuardrailPolicyProvider
{
    /// <summary>The configuration section.</summary>
    public const string Section = "Lari:Guardrails";

    /// <inheritdoc />
    public ValueTask<GuardrailPolicy> GetPolicyAsync(string tenantId, string? agentId, CancellationToken cancellationToken = default)
    {
        var root = configuration.GetSection(Section);
        var policy = new GuardrailPolicy();
        root.Bind(policy);
        if (!string.IsNullOrWhiteSpace(tenantId))
        {
            root.GetSection($"Tenants:{tenantId}").Bind(policy);
        }

        if (!string.IsNullOrWhiteSpace(agentId))
        {
            root.GetSection($"Agents:{agentId}").Bind(policy);
        }

        return ValueTask.FromResult(policy);
    }
}

/// <summary>Writes each evaluation to the log: stage, verdict, reason codes and sizes, never the text.</summary>
public sealed class LoggingGuardrailAuditSink(ILogger<LoggingGuardrailAuditSink> logger) : IGuardrailAuditSink
{
    /// <inheritdoc />
    public ValueTask RecordAsync(GuardrailAuditRecord record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        logger.Log(
            record.Verdict == GuardrailVerdict.Pass ? LogLevel.Debug : LogLevel.Information,
            "Guardrail {Stage} {Mode}: {Verdict} [{ReasonCodes}] after {Layers}. Tenant={TenantId} Agent={AgentId} Run={RunId} Tool={ToolName} Characters={Characters} DurationMs={DurationMs}",
            record.Stage,
            record.Mode,
            record.Verdict,
            string.Join(",", record.Findings.Select(finding => finding.Code).Distinct()),
            string.Join(",", record.Layers),
            record.TenantId,
            record.AgentId,
            record.RunId,
            record.ToolName,
            record.ContentCharacters,
            (long)record.Duration.TotalMilliseconds);
        return ValueTask.CompletedTask;
    }
}
