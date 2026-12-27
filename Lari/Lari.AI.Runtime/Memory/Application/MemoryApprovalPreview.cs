using System.Text.Json;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Core.Tools.Ports;

namespace Lari.AI.Runtime.Memory.Application;

/// <summary>
/// Shows the text of the memory a <c>delete_memory</c> call would forget, so it is not approved by its id alone. A memory is private:
/// only the person who asked, who owns it, reads it here.
/// </summary>
public sealed class MemoryApprovalPreview(IMemoryService memories) : IApprovalPreviewSource
{
    /// <inheritdoc />
    public bool Handles(string toolName) => toolName == "delete_memory";

    /// <inheritdoc />
    public async ValueTask<ApprovalPreview?> ReadAsync(ApprovalPreviewRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var context = request.Context;
        if (!string.Equals(context.UserId, request.RequestedBy, StringComparison.OrdinalIgnoreCase)) return null;
        string? memoryId;
        try
        {
            memoryId = ApprovalChanges.Argument(context.Arguments, "memoryId")?.Trim();
        }
        catch (JsonException)
        {
            return null;
        }

        if (string.IsNullOrEmpty(memoryId)) return null;
        var text = (await memories.GetAsync(context.TenantId, context.UserId, memoryId, cancellationToken).ConfigureAwait(false))?.Content
            // Not every backend reads by id: the list carries the text the person sees in their memories.
            ?? (await memories.ListByUserAsync(context.TenantId, context.UserId, cancellationToken: cancellationToken).ConfigureAwait(false))
                .FirstOrDefault(entry => entry.MemoryId == memoryId)?.Detail;
        return string.IsNullOrWhiteSpace(text) ? new ApprovalPreview { Missing = true } : new ApprovalPreview { Lines = [text] };
    }
}
