using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Tools.Reflection;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Reflection;

namespace Lari.AI.Runtime.Tools.Infrastructure.InMemory;

/// <summary>A tool registry that keeps the tools in memory.</summary>
public sealed class InMemoryToolRegistry : IToolRegistry
{
    private readonly ConcurrentDictionary<string, ReflectionToolDefinition> _tools = new(StringComparer.OrdinalIgnoreCase);
    private readonly ToolDiscoveryMode _discovery;
    private readonly ConcurrentQueue<string> _legacyRegistrations = new();

    /// <param name="agentRegistry">Not used: agents are no longer exposed as tools, delegation goes through the runtime. Kept so existing callers compile.</param>
    /// <param name="discovery">How methods are found when a type is registered.</param>
    public InMemoryToolRegistry(IAgentRegistry? agentRegistry = null, ToolDiscoveryMode discovery = ToolDiscoveryMode.OptIn)
    {
        _discovery = discovery;
    }

    /// <summary>
    /// <c>TypeName.MethodName</c> of every method registered without an attribute in
    /// <see cref="ToolDiscoveryMode.Legacy"/> mode, so a host can log them at start-up and migrate.
    /// </summary>
    public IReadOnlyList<string> LegacyRegistrations => _legacyRegistrations.ToArray();

    /// <summary>Registers the public tool methods of the instance.</summary>
    public ValueTask RegisterAsync<TTool>(TTool instance, string? moduleName = null, CancellationToken cancellationToken = default)
        => RegisterAsync(typeof(TTool), instance, moduleName, cancellationToken);

    /// <summary>Registers the public tool methods of the type, on the instance when given.</summary>
    public ValueTask RegisterAsync(Type targetType, object? instance = null, string? moduleName = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        instance ??= Activator.CreateInstance(targetType);

        // The whole type is checked before anything is added, so a failed registration leaves none of it behind.
        var definitions = new List<ReflectionToolDefinition>();
        foreach (var method in targetType.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
        {
            if (method.IsSpecialName)
            {
                continue;
            }

            var description = method.GetCustomAttribute<DescriptionAttribute>()?.Description
                ?? method.Name;

            var lariToolAttr = method.GetCustomAttribute<LariToolAttribute>();
            var optedIn = lariToolAttr is not null || method.GetCustomAttribute<ToolNameAttribute>() is not null;
            if (!optedIn)
            {
                if (_discovery == ToolDiscoveryMode.OptIn)
                {
                    continue;
                }

                _legacyRegistrations.Enqueue($"{targetType.Name}.{method.Name}");
            }

            var toolName = lariToolAttr?.Name
                ?? method.GetCustomAttribute<ToolNameAttribute>()?.Name
                ?? method.Name;

            var parameters = method.GetParameters()
                .Where(parameter =>
                    parameter.ParameterType != typeof(ToolInvocationContext)
                    && parameter.ParameterType != typeof(CancellationToken))
                .Select(parameter => new ReflectionToolParameterDefinition(
                    parameter.Name ?? parameter.ParameterType.Name,
                    parameter.GetCustomAttribute<DescriptionAttribute>()?.Description,
                    parameter.ParameterType,
                    !parameter.IsOptional,
                    parameter.HasDefaultValue ? parameter.DefaultValue : null))
                .ToArray();

            var definition = new ReflectionToolDefinition(
                toolName,
                description,
                method.Name,
                targetType,
                method,
                parameters,
                instance)
            {
                Annotation = lariToolAttr?.Annotation,
                Risk = lariToolAttr?.Risk ?? ToolRisk.ReadOnly,
                RequiresApproval = lariToolAttr?.RequiresApproval ?? false,
                ApprovalRequirement = RequirementOf(lariToolAttr, toolName),
                ExecutionMode = lariToolAttr?.ExecutionMode ?? ToolExecutionMode.Inline,
                IsIdempotent = lariToolAttr?.Idempotent ?? false,
                IsPolling = lariToolAttr?.Polling ?? false,
                HideApprovalArguments = lariToolAttr?.HideApprovalArguments ?? false,
                Strict = lariToolAttr?.Strict ?? false,
                AllowCodeCalls = lariToolAttr?.AllowCodeCalls ?? false,
                RequiredRoles = lariToolAttr?.RequiredRoles ?? Array.Empty<string>(),
                RequiredPermissions = lariToolAttr?.RequiredPermissions ?? Array.Empty<string>(),
                OwnerModule = moduleName,
                InputSchemaJson = ToolSchemaGenerator.Generate(parameters),
                MaxConcurrency = NullIfZero(lariToolAttr?.MaxConcurrency),
                MaxCallsPerMinute = NullIfZero(lariToolAttr?.MaxCallsPerMinute),
                MaxOutputLines = NullIfZero(lariToolAttr?.MaxOutputLines),
                MaxOutputCharacters = NullIfZero(lariToolAttr?.MaxOutputCharacters)
            };

            definitions.Add(definition);
        }

        var seen = new Dictionary<string, ReflectionToolDefinition>(StringComparer.OrdinalIgnoreCase);
        foreach (var definition in definitions)
        {
            if (_tools.TryGetValue(definition.Name, out var existing)
                || seen.TryGetValue(definition.Name, out existing))
            {
                if (existing.TargetType != definition.TargetType || existing.Method != definition.Method)
                {
                    throw new InvalidOperationException(
                        $"Tool '{definition.Name}' is already registered by {existing.TargetType.Name}; {definition.TargetType.Name} cannot replace it.");
                }
            }

            seen[definition.Name] = definition;
        }

        foreach (var definition in definitions)
        {
            _tools[definition.Name] = definition;
        }

        return ValueTask.CompletedTask;
    }

    private static ToolDescriptor ToDescriptor(ReflectionToolDefinition t)
        => new(
            t.Name,
            t.Description,
            t.Parameters.Select(p => new ToolParameterDescriptor(
                p.Name,
                p.Description,
                p.ParameterType.Name,
                p.IsRequired,
                p.DefaultValue)).ToArray())
        {
            Annotation = t.Annotation,
            Risk = t.Risk,
            RequiresApproval = t.RequiresApproval,
            ApprovalRequirement = t.ApprovalRequirement,
            ExecutionMode = t.ExecutionMode,
            IsIdempotent = t.IsIdempotent,
            IsPolling = t.IsPolling,
            HideApprovalArguments = t.HideApprovalArguments,
            Strict = t.Strict,
            AllowCodeCalls = t.AllowCodeCalls,
            RequiredRoles = t.RequiredRoles,
            RequiredPermissions = t.RequiredPermissions,
            OwnerModule = t.OwnerModule,
            InputSchemaJson = t.InputSchemaJson,
            MaxConcurrency = t.MaxConcurrency,
            MaxCallsPerMinute = t.MaxCallsPerMinute,
            MaxOutputLines = t.MaxOutputLines,
            MaxOutputCharacters = t.MaxOutputCharacters
        };

    private static ApprovalRequirement? RequirementOf(LariToolAttribute? attribute, string toolName)
    {
        if (attribute?.ApprovalRequirement is not { } sourceType)
        {
            return null;
        }

        var requirement = (Activator.CreateInstance(sourceType) as IApprovalRequirementSource)?.Requirement;
        if (requirement is not { Fields.Count: > 0 })
        {
            throw new InvalidOperationException(
                $"Tool '{toolName}': {sourceType.Name} must implement IApprovalRequirementSource and declare at least one field.");
        }

        if (attribute.ExecutionMode == ToolExecutionMode.Background)
        {
            throw new InvalidOperationException($"Tool '{toolName}': a tool with an approval requirement cannot run in the background.");
        }

        return requirement;
    }

    // An attribute cannot hold a null, so 0 stands for "not set".
    private static int? NullIfZero(int? value) => value is > 0 ? value : null;

    internal bool TryGet(string toolName, out ReflectionToolDefinition toolDefinition)
        => _tools.TryGetValue(toolName, out toolDefinition!);

    internal IReadOnlyList<ReflectionToolDefinition> ListAll()
        => _tools.Values.ToArray();

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<ToolDescriptor>> ListAsync(
        ToolQuery query,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        IEnumerable<ReflectionToolDefinition> source = _tools.Values;

        if (query.Names is { Count: > 0 })
        {
            var namesSet = new HashSet<string>(query.Names, StringComparer.OrdinalIgnoreCase);
            source = source.Where(t => namesSet.Contains(t.Name));
        }

        IReadOnlyList<ToolDescriptor> descriptors = source.Select(ToDescriptor).ToList();
        return ValueTask.FromResult(descriptors);
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<ToolDescriptor>> ListAsync(
        ToolQuery query,
        string tenantId,
        CancellationToken cancellationToken = default)
        => ListAsync(query, cancellationToken);

    /// <inheritdoc />
    public ValueTask<ToolDescriptor?> GetDescriptorAsync(string name, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(_tools.TryGetValue(name, out var t) ? ToDescriptor(t) : null);

    /// <inheritdoc />
    public ValueTask<ToolDescriptor?> GetDescriptorAsync(
        string name,
        string tenantId,
        CancellationToken cancellationToken = default)
        => GetDescriptorAsync(name, cancellationToken);
}
