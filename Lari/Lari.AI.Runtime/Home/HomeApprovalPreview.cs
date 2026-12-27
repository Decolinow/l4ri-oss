using System.Text.Json;
using Lari.AI.Core.Home.Domain;
using Lari.AI.Core.Home.Ports;
using Lari.AI.Core.Tools.Ports;

namespace Lari.AI.Runtime.Home;

/// <summary>Names the device of a high risk home call for the person who approves it, so the card does not only say the action.</summary>
public sealed class HomeApprovalPreview(IHomeAutomationClient client) : IApprovalPreviewSource
{
    private const int NameLength = 60;

    /// <inheritdoc />
    public bool Handles(string toolName) => toolName == HomeToolNames.ActHigh;

    /// <inheritdoc />
    public async ValueTask<ApprovalPreview?> ReadAsync(ApprovalPreviewRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        string? entityId;
        try
        {
            using var document = JsonDocument.Parse(request.Context.Arguments);
            entityId = document.RootElement.GetProperty("entityId").GetString();
        }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return null;
        }

        var entity = string.IsNullOrWhiteSpace(entityId)
            ? null
            : await client.GetEntityAsync(request.Context.TenantId, entityId, cancellationToken).ConfigureAwait(false);
        return entity is null ? null : new ApprovalPreview { Subject = HomeText.Name(entity, NameLength) };
    }
}
