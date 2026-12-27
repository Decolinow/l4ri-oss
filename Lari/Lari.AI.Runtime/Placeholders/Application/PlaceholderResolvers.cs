using Lari.AI.Core.Placeholders.Domain;
using Lari.AI.Core.Placeholders.Ports;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Runtime.Tools.BuiltIn;
using Lari.AI.Runtime.Tools.Pipeline;

namespace Lari.AI.Runtime.Placeholders.Application;

/// <summary>Resolves fixed-text placeholders.</summary>
public sealed class FixedValuePlaceholderResolver : IPlaceholderResolver
{
    /// <inheritdoc />
    public PlaceholderSourceKind Source => PlaceholderSourceKind.Fixed;

    /// <inheritdoc />
    public ValueTask<string?> ResolveAsync(
        PlaceholderDefinition definition,
        PlaceholderResolutionContext context,
        CancellationToken cancellationToken = default)
        => new(definition.Value ?? definition.DefaultValue);
}

/// <summary>Resolves environment-variable placeholders.</summary>
public sealed class EnvironmentVariablePlaceholderResolver : IPlaceholderResolver
{
    /// <inheritdoc />
    public PlaceholderSourceKind Source => PlaceholderSourceKind.EnvironmentVariable;

    /// <inheritdoc />
    public ValueTask<string?> ResolveAsync(
        PlaceholderDefinition definition,
        PlaceholderResolutionContext context,
        CancellationToken cancellationToken = default)
    {
        var variableName = definition.Value;
        // A tenant writes these definitions, and the process environment holds the host's keys and connection strings.
        var resolved = string.IsNullOrEmpty(variableName) || SystemTools.LooksSensitive(variableName)
            ? null
            : Environment.GetEnvironmentVariable(variableName);

        return new ValueTask<string?>(resolved ?? definition.DefaultValue);
    }
}

/// <summary>
/// Resolves a placeholder by invoking a registered tool through the tool-call pipeline, but only when the tool is
/// read-only and does not require approval. The call is resolved for the tenant and authorized exactly like a
/// model-requested call, and it has the same per-tool time limit. The resolver fails closed: when the pipeline refuses
/// the call, the tool is not read-only, or the invocation fails, it returns the definition's default value.
/// </summary>
public sealed class ToolResultPlaceholderResolver(IToolCallPipeline pipeline) : IPlaceholderResolver
{
    private readonly IToolCallPipeline _pipeline = pipeline;

    /// <inheritdoc />
    public PlaceholderSourceKind Source => PlaceholderSourceKind.ToolResult;

    /// <inheritdoc />
    public async ValueTask<string?> ResolveAsync(
        PlaceholderDefinition definition,
        PlaceholderResolutionContext context,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(definition.ToolName))
        {
            return definition.DefaultValue;
        }

        var invocationContext = new ToolInvocationContext(
            ToolUseId: $"placeholder:{definition.Name}",
            ToolName: definition.ToolName,
            Arguments: string.IsNullOrWhiteSpace(definition.ToolArguments) ? "{}" : definition.ToolArguments,
            RunId: context.RunId,
            TenantId: context.TenantId)
        {
            UserId = context.UserId,
            SessionId = context.SessionId,
            PermissionCeiling = context.PermissionCeiling
        };

        try
        {
            var prepared = await _pipeline.PrepareAsync(
                new ToolCallRequest(invocationContext, ToolCallOrigin.Placeholder),
                cancellationToken);
            if (prepared.Status != ToolCallStatus.Ready
                || prepared.Descriptor is null
                || !IsReadOnlyWithoutApproval(prepared.Descriptor))
            {
                return definition.DefaultValue;
            }

            var outcome = await _pipeline.InvokeAsync(prepared, cancellationToken);
            return outcome.Status != ToolCallStatus.Completed || outcome.Result.IsError
                ? definition.DefaultValue
                : outcome.Result.Response;
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested is false)
        {
            return definition.DefaultValue;
        }
    }

    // Anything other than an explicit ReadOnly risk is refused, so a future risk level fails closed.
    private static bool IsReadOnlyWithoutApproval(ToolDescriptor descriptor) =>
        descriptor.Risk == ToolRisk.ReadOnly && !descriptor.RequiresApproval;
}
