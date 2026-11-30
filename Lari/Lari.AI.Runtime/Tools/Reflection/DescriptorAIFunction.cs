using Lari.AI.Core.Tools.Domain;
using Microsoft.Extensions.AI;
using System.Text.Json;

namespace Lari.AI.Runtime.Tools.Reflection;

internal sealed class DescriptorAIFunction : AIFunction
{
    private readonly JsonElement _jsonSchema;

    public DescriptorAIFunction(ToolDescriptor descriptor)
    {
        Name = descriptor.Name;
        Description = descriptor.Description;
        _jsonSchema = JsonDocument.Parse(
            descriptor.InputSchemaJson ?? ToolSchemaFromParameters.Build(descriptor.Parameters)).RootElement.Clone();
    }

    public override string Name { get; }

    public override string Description { get; }

    public override JsonElement JsonSchema => _jsonSchema;

    protected override ValueTask<object?> InvokeCoreAsync(
        AIFunctionArguments arguments,
        CancellationToken cancellationToken)
        => ValueTask.FromResult<object?>("deferred");
}
