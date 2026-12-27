using Lari.AI.Core.Tools.Domain;
using Lari.AI.Runtime.Agents.Application;
using Microsoft.Extensions.AI;
using System.Text.Json;

namespace Lari.AI.Runtime.Tools.Reflection;

internal sealed class DescriptorAIFunction : AIFunction
{
    private readonly JsonElement _jsonSchema;

    public DescriptorAIFunction(ToolDescriptor descriptor)
    {
        Name = descriptor.Name;
        var properties = new Dictionary<string, object?>();
        if (CodeExecutionConventions.MayBeCalledFromCode(descriptor))
        {
            properties[CodeExecutionConventions.AllowCodeCallerKey] = true;
        }

        if (descriptor.Strict)
        {
            // Read by the model clients; a plain string because they do not reference the runtime.
            properties["lari.tool.strict"] = true;
        }

        AdditionalProperties = properties.Count > 0 ? properties : base.AdditionalProperties;
        Description = descriptor.Description;
        _jsonSchema = JsonDocument.Parse(
            descriptor.InputSchemaJson ?? ToolSchemaFromParameters.Build(descriptor.Parameters)).RootElement.Clone();
    }

    public override string Name { get; }

    public override IReadOnlyDictionary<string, object?> AdditionalProperties { get; }

    public override string Description { get; }

    public override JsonElement JsonSchema => _jsonSchema;

    protected override ValueTask<object?> InvokeCoreAsync(
        AIFunctionArguments arguments,
        CancellationToken cancellationToken)
        => ValueTask.FromResult<object?>("deferred");
}
