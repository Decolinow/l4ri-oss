using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Tools.Infrastructure.InMemory;
using System.Globalization;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Lari.AI.Runtime.Tools.Reflection;

/// <summary>Invokes the tools of an <see cref="InMemoryToolRegistry"/> by reflection.</summary>
public sealed class ReflectionToolInvoker(InMemoryToolRegistry toolRegistry) : IToolInvoker
{
    // The schema writes enums as their names, also inside objects and arrays; the converter reads names and numbers.
    private static readonly JsonSerializerOptions ArgumentOptions = new() { Converters = { new JsonStringEnumConverter() } };

    /// <inheritdoc />
    public async ValueTask<ToolInvocationResult> InvokeAsync(
        ToolInvocationContext context,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!toolRegistry.TryGet(context.ToolName, out var toolDefinition))
        {
            throw new InvalidOperationException($"Tool '{context.ToolName}' is not registered.");
        }

        var argumentsObject = ParseArguments(
            context.Arguments,
            toolDefinition,
            context,
            cancellationToken);
        var targetInstance = toolDefinition.Instance ?? (toolDefinition.Method.IsStatic ? null : Activator.CreateInstance(toolDefinition.TargetType));
        object? result;
        try
        {
            try
            {
                result = toolDefinition.Method.Invoke(targetInstance, argumentsObject);
            }
            catch (TargetInvocationException exception) when (exception.InnerException is not null)
            {
                // A tool that throws before returning must surface its own exception, not the reflection wrapper.
                ExceptionDispatchInfo.Capture(exception.InnerException).Throw();
                throw;
            }

            result = await UnwrapAsync(result, toolDefinition.Method.ReturnType);
        }
        catch (ToolExecutionException failure)
        {
            // An expected failure the tool reported on purpose: an error result with the tool's own short message.
            return new ToolInvocationResult(context.ToolUseId, failure.Message, IsError: true)
            {
                ErrorCode = failure.ErrorCode,
                IsRetryable = failure.IsRetryable
            };
        }

        return new ToolInvocationResult(context.ToolUseId, Format(result));
    }

    /// <summary>
    /// Awaits <c>Task</c>, <c>Task&lt;T&gt;</c>, <c>ValueTask</c> and <c>ValueTask&lt;T&gt;</c> results, chosen from the
    /// declared return type because a boxed value task is not recognisable by its runtime type alone.
    /// </summary>
    private static async ValueTask<object?> UnwrapAsync(object? result, Type returnType)
    {
        if (result is null)
        {
            return null;
        }

        if (result is Task task)
        {
            await task.ConfigureAwait(false);
            return returnType.IsGenericType
                ? returnType.GetProperty("Result")?.GetValue(task)
                : null;
        }

        if (returnType == typeof(ValueTask))
        {
            await ((ValueTask)result).ConfigureAwait(false);
            return null;
        }

        if (returnType.IsGenericType && returnType.GetGenericTypeDefinition() == typeof(ValueTask<>))
        {
            var asTask = (Task)returnType.GetMethod(nameof(ValueTask<int>.AsTask))!.Invoke(result, null)!;
            await asTask.ConfigureAwait(false);
            return asTask.GetType().GetProperty("Result")?.GetValue(asTask);
        }

        return result;
    }

    private static string Format(object? value)
        => value switch
        {
            null => string.Empty,
            string text => text,
            IConvertible or Guid or DateTimeOffset => Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty,
            _ => JsonSerializer.Serialize(value, value.GetType())
        };

    private static object?[] ParseArguments(
        string arguments,
        ReflectionToolDefinition toolDefinition,
        ToolInvocationContext context,
        CancellationToken cancellationToken)
    {
        var parsed = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(arguments))
        {
            var values = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(arguments) ?? [];
            // Tool schemas are case-insensitive at the reflection boundary. This
            // matches the method-parameter lookup below and accepts providers that
            // normalize names differently (camelCase/PascalCase) without weakening
            // the additional-properties policy in the model-facing schema.
            foreach (var pair in values)
            {
                parsed[pair.Key] = pair.Value;
            }
        }
        var unknown = parsed.Keys
            .Where(key => !toolDefinition.Parameters.Any(parameter =>
                parameter.Name.Equals(key, StringComparison.OrdinalIgnoreCase)))
            .ToArray();
        if (unknown.Length > 0)
        {
            throw new ArgumentException($"Unknown argument(s): {string.Join(", ", unknown)}.");
        }

        var parameters = new List<object?>();

        foreach (var methodParameter in toolDefinition.Method.GetParameters())
        {
            if (methodParameter.ParameterType == typeof(ToolInvocationContext))
            {
                parameters.Add(context);
                continue;
            }

            if (methodParameter.ParameterType == typeof(CancellationToken))
            {
                parameters.Add(cancellationToken);
                continue;
            }

            var parameter = toolDefinition.Parameters.First(candidate =>
                candidate.Name.Equals(
                    methodParameter.Name,
                    StringComparison.OrdinalIgnoreCase));
            JsonElement jsonValue = default;
            var valueExists = parsed.TryGetValue(parameter.Name, out jsonValue);
            if (!valueExists)
            {
                if (parameter.IsRequired)
                {
                    throw new ArgumentException(
                        $"The parameter '{parameter.Name}' is required.");
                }

                parameters.Add(parameter.DefaultValue);
                continue;
            }

            parameters.Add(ConvertJsonElement(jsonValue, parameter.ParameterType));
        }

        return parameters.ToArray();
    }

    private static object? ConvertJsonElement(JsonElement jsonElement, Type targetType)
    {
        var underlyingType = Nullable.GetUnderlyingType(targetType);
        if (underlyingType is not null)
        {
            return jsonElement.ValueKind == JsonValueKind.Null
                ? null
                : ConvertJsonElement(jsonElement, underlyingType);
        }

        if (targetType == typeof(string))
        {
            return jsonElement.GetString();
        }

        if (targetType == typeof(int))
        {
            return jsonElement.ValueKind == JsonValueKind.String
                ? int.Parse(jsonElement.GetString()!, CultureInfo.InvariantCulture)
                : jsonElement.GetInt32();
        }

        if (targetType == typeof(long))
        {
            return jsonElement.ValueKind == JsonValueKind.String
                ? long.Parse(jsonElement.GetString()!, CultureInfo.InvariantCulture)
                : jsonElement.GetInt64();
        }

        if (targetType == typeof(bool))
        {
            return jsonElement.ValueKind == JsonValueKind.String
                ? bool.Parse(jsonElement.GetString()!)
                : jsonElement.GetBoolean();
        }

        if (targetType == typeof(double))
        {
            return jsonElement.ValueKind == JsonValueKind.String
                ? double.Parse(jsonElement.GetString()!, CultureInfo.InvariantCulture)
                : jsonElement.GetDouble();
        }

        if (targetType == typeof(Guid))
        {
            return jsonElement.GetGuid();
        }

        if (targetType.IsEnum && jsonElement.ValueKind == JsonValueKind.String)
        {
            return Enum.Parse(targetType, jsonElement.GetString()!, ignoreCase: true);
        }

        return jsonElement.Deserialize(targetType, ArgumentOptions);
    }
}
