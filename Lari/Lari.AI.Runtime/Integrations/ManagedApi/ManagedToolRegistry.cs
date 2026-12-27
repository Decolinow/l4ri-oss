using Lari.AI.Core.Integrations.Domain;
using Lari.AI.Core.Integrations.Ports;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Runtime.Tools.Reflection;
using Lari.AI.Core.Tools.Ports;

namespace Lari.AI.Runtime.Integrations.ManagedApi;

/// <summary>A tool registry of the managed API tools and MCP tools of the integration catalog.</summary>
public sealed class ManagedToolRegistry : IToolRegistry
{
    private readonly IIntegrationCatalogStore _catalog;

    /// <summary>Creates the registry over the catalog.</summary>
    public ManagedToolRegistry(IIntegrationCatalogStore catalog)
    {
        _catalog = catalog;
    }

    // Managed tools belong to a tenant. Listing without a tenant would read every tenant's tools, so it is refused
    // rather than answered. Descriptor lookups without a tenant cannot establish visibility and return
    // no result; runtime callers use them only to check static registries before falling back to an agent snapshot.
    /// <inheritdoc />
    public ValueTask<IReadOnlyList<ToolDescriptor>> ListAsync(ToolQuery query, CancellationToken cancellationToken = default)
        => throw new InvalidOperationException("Managed tools are tenant-owned; list them with a tenant.");

    /// <inheritdoc />
    public ValueTask<ToolDescriptor?> GetDescriptorAsync(string name, CancellationToken cancellationToken = default)
        => ValueTask.FromResult<ToolDescriptor?>(null);

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<ToolDescriptor>> ListAsync(
        ToolQuery query,
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        var descriptors = new List<ToolDescriptor>();
        descriptors.AddRange((await _catalog.ListApiToolsAsync(tenantId, cancellationToken))
            .Where(tool => tool.IsEnabled)
            .Select(ToDescriptor));
        descriptors.AddRange((await _catalog.ListMcpServersAsync(tenantId, cancellationToken))
            .Where(server => server.IsEnabled)
            .SelectMany(server => server.Tools)
            .Where(tool => tool.IsEnabled)
            .Select(ToDescriptor));

        if (query.Names is { Count: > 0 })
        {
            var names = query.Names.ToHashSet(
                StringComparer.OrdinalIgnoreCase);
            descriptors = descriptors
                .Where(descriptor => names.Contains(descriptor.Name))
                .ToList();
        }

        return descriptors;
    }

    /// <inheritdoc />
    public async ValueTask<ToolDescriptor?> GetDescriptorAsync(
        string name,
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        // Tenant-scoped lookups so a name collision with another
        // tenant's API tool/MCP tool never surfaces that tenant's
        // description/parameter schema to this one.
        var apiTool = await _catalog.FindApiToolByExposedNameAsync(
            name,
            tenantId,
            cancellationToken);
        if (apiTool is { IsEnabled: true })
        {
            return ToDescriptor(apiTool);
        }

        var server = await _catalog.FindMcpServerByToolNameAsync(
            name,
            tenantId,
            cancellationToken);
        var mcpTool = server is { IsEnabled: true }
            ? server.Tools.FirstOrDefault(tool =>
                tool.IsEnabled
                && tool.ExposedName.Equals(
                    name,
                    StringComparison.OrdinalIgnoreCase))
            : null;
        return mcpTool is null ? null : ToDescriptor(mcpTool);
    }

    /// <summary>Builds the descriptor of an API tool.</summary>
    public static ToolDescriptor ToDescriptor(ApiToolRecord tool)
    {
        var parameters = tool.Parameters.Select(parameter =>
            new ToolParameterDescriptor(
                parameter.Name,
                parameter.Description,
                parameter.Type,
                parameter.IsRequired,
                parameter.DefaultValue))
            .ToArray();
        return new ToolDescriptor(tool.ExposedName, tool.Description, parameters)
        {
            Risk = tool.Risk,
            RequiresApproval = tool.RequiresApproval,
            RequiredRoles = tool.RequiredRoles,
            RequiredPermissions = tool.RequiredPermissions,
            Timeout = TimeSpan.FromSeconds(tool.TimeoutSeconds),
            Annotation = tool.Annotation,
            ExecutionMode = tool.ExecutionMode,
            IsParallelSafe = true,
            // The flat parameters of an API tool are complete, so the schema is built from them.
            InputSchemaJson = ToolSchemaFromParameters.Build(parameters)
        };
    }

    /// <summary>Builds the descriptor of an MCP tool.</summary>
    public static ToolDescriptor ToDescriptor(ManagedMcpTool tool)
        => new(
            tool.ExposedName,
            tool.Description,
            tool.Parameters)
        {
            Risk = tool.Risk,
            RequiresApproval = tool.RequiresApproval,
            RequiredRoles = tool.RequiredRoles,
            RequiredPermissions = tool.RequiredPermissions,
            IsParallelSafe = false,
            FromMcpServer = true,
            Annotation = tool.Annotation,
            ExecutionMode = tool.ExecutionMode,
            // The server's own schema, unchanged, so nested objects, enums and array items reach the model.
            InputSchemaJson = IsUsableSchema(tool.InputSchema) ? tool.InputSchema : null
        };

    // Stored rows may hold garbage; only text that parses as a JSON object is used, and it is never repaired.
    private static bool IsUsableSchema(string? schema)
    {
        if (string.IsNullOrWhiteSpace(schema))
        {
            return false;
        }

        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(schema);
            return document.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object;
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }
    }
}
