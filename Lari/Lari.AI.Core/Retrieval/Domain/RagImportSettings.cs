namespace Lari.AI.Core.Retrieval.Domain;

/// <summary>
/// Tenant-scoped limits for the batch document import screen. When no settings
/// are stored for a tenant, <see cref="CreateDefault"/> is the effective
/// configuration.
/// </summary>
public sealed record RagImportSettings
{
    /// <summary>Tenant the settings belong to.</summary>
    public required string TenantId { get; init; }
    /// <summary>Most files in one upload batch. Default 10.</summary>
    public int MaxUploadBatchSize { get; init; } = 10;
    /// <summary>Largest file, in megabytes. Default 25.</summary>
    public int MaxFileSizeMb { get; init; } = 25;
    /// <summary>
    /// File extensions accepted for import, with the leading dot. Defaults to <see cref="DefaultAllowedExtensions"/>.
    /// </summary>
    public IReadOnlyList<string> AllowedExtensions { get; init; } = DefaultAllowedExtensions;

    /// <summary>The extensions accepted by default: .txt, .md, .csv, .json, .html, .pdf, .docx, .xlsx, .xls, .pptx, .png, .jpg and .jpeg.</summary>
    public static IReadOnlyList<string> DefaultAllowedExtensions { get; } =
    [
        ".txt",
        ".md",
        ".csv",
        ".json",
        ".html",
        ".pdf",
        ".docx",
        ".xlsx",
        ".xls",
        ".pptx",
        ".png",
        ".jpg",
        ".jpeg"
    ];

    /// <summary>The default settings of a tenant.</summary>
    public static RagImportSettings CreateDefault(string tenantId) => new() { TenantId = tenantId };
}
