using Lari.AI.Core.Tools.Domain;

namespace Lari.AI.Core.Tools.Ports;

/// <summary>
/// What a call would make, told in data the screen puts into words. The values come from the store, never from the model.
/// </summary>
public sealed record ApprovalPreview
{
    /// <summary>Who or what it is for or about, such as the name of the person who watches or of a persona.</summary>
    public string? Subject { get; init; }

    /// <summary>The version of the stored script, starting at 1; null when the thing has no versions.</summary>
    public int? Version { get; init; }

    /// <summary>The brand it belongs to; null for a personal request.</summary>
    public string? BrandId { get; init; }

    /// <summary>The whole script, one line or scene each.</summary>
    public IReadOnlyList<string> Lines { get; init; } = [];

    /// <summary>The length of the result, in seconds.</summary>
    public double? Seconds { get; init; }

    /// <summary>How long it is expected to take, in minutes.</summary>
    public double? EstimatedMinutes { get; init; }

    /// <summary>True when what the call names no longer exists: the call can be rejected but has nothing to show.</summary>
    public bool Missing { get; init; }
}

/// <summary>A call waiting for approval and the person who asked for it.</summary>
/// <param name="Context">The call; its user is the person who reads the approval.</param>
/// <param name="RequestedBy">The person whose run made the call.</param>
public sealed record ApprovalPreviewRequest(ToolInvocationContext Context, string? RequestedBy);

/// <summary>
/// Shows the person who approves a call what it would make. An implementation applies the access rules of its records to the reader
/// and answers null when that person may not see them.
/// </summary>
public interface IApprovalPreviewSource
{
    /// <summary>Whether this source can preview a call of <paramref name="toolName"/>.</summary>
    bool Handles(string toolName);

    /// <summary>The preview of the call, or null when the reader may not see it.</summary>
    ValueTask<ApprovalPreview?> ReadAsync(ApprovalPreviewRequest request, CancellationToken cancellationToken);
}

/// <summary>Reads the preview of a call from the registered <see cref="IApprovalPreviewSource"/>s.</summary>
public static class ApprovalPreviews
{
    private const int MaxLines = 100;
    private const int MaxLineLength = 2000;

    /// <summary>True when a source previews calls of the tool: a null preview of such a call is one the reader could not be shown.</summary>
    public static bool Handles(IEnumerable<IApprovalPreviewSource>? sources, string toolName)
        => sources?.Any(source => source.Handles(toolName)) == true;

    /// <summary>The redacted preview, or null when no source handles the tool or it cannot be read.</summary>
    public static async ValueTask<ApprovalPreview?> ReadAsync(
        IEnumerable<IApprovalPreviewSource>? sources, ApprovalPreviewRequest request, CancellationToken cancellationToken)
    {
        var source = sources?.FirstOrDefault(candidate => candidate.Handles(request.Context.ToolName));
        if (source is null) return null;
        try
        {
            if (await source.ReadAsync(request, cancellationToken).ConfigureAwait(false) is not { } preview) return null;
            return preview with
            {
                Subject = preview.Subject is null ? null : Clean(preview.Subject),
                Lines = [.. preview.Lines.Take(MaxLines).Select(Clean)]
            };
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            // A preview never stops an approval from being listed: the card then shows the call only.
            return null;
        }
    }

    private static string Clean(string value) => SensitiveText.RedactAndCap(value, MaxLineLength).Text;
}
