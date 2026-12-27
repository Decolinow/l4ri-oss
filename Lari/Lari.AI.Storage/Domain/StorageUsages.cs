namespace Lari.AI.Storage.Domain;

/// <summary>
/// The storage usage ids that framework adapters resolve through
/// <see cref="Application.IStorageUsageResolver"/>, and the compatibility aliases of renamed usages.
/// </summary>
public static class StorageUsages
{
    /// <summary>The media a Social adapter reads to publish (Facebook Page, Instagram, TikTok, YouTube).</summary>
    public const string SocialMedia = "social-media";

    /// <summary>
    /// The media a Channels adapter reads or writes (WhatsApp downloads). Also the deprecated former name of
    /// <see cref="SocialMedia"/>, which is still honored as an alias when no <c>social-media</c> preference or binding
    /// exists. Deprecated as a Social usage since 0.1.0-beta-01.
    /// </summary>
    public const string ChannelMedia = "channel-media";

    /// <summary>
    /// The durable state of a channel adapter (the WhatsApp webhook inbox, the outbox and the processed-event record)
    /// when the adapter runs its blob-backed stores.
    /// </summary>
    public const string ChannelStore = "channel-store";

    /// <summary>
    /// Media produced by a generation provider (speech, image, video, talking avatar) that a host keeps. The reference
    /// avatar sample stores its outputs through this usage; the providers themselves return bytes and write nothing.
    /// </summary>
    public const string GeneratedMedia = "generated-media";

    /// <summary>Uploaded agent files: chat attachments, run attachments and files an external CLI agent produced.</summary>
    public const string AgentFiles = "agent-files";

    /// <summary>Tool outputs too long to return inline, saved for the agent to read back by path.</summary>
    public const string ToolOutput = "tool-output";

    /// <summary>The per-run working directories of external CLI agents.</summary>
    public const string CliWorkspace = "cli-workspace";

    /// <summary>The encrypted, resumable sessions of external CLI agents.</summary>
    public const string CliSessions = "cli-sessions";

    /// <summary>The Parquet files of the usage export (ledger, generation rows and rollups), one folder per UTC day.</summary>
    public const string UsageExport = "usage-export";

    /// <summary>
    /// Per-user files that expire and that only their owner reads: an attached image, a video a host module produced for the user.
    /// Written and read by <c>IUserMediaStore</c>; the key is <c>user-media/{hash(tenant)}/{hash(owner)}/{mediaId}</c>.
    /// </summary>
    public const string UserMedia = "user-media";

    /// <summary>
    /// The original files of knowledge base documents, kept at ingestion so they can be downloaded when the tenant allows it.
    /// </summary>
    public const string RagSources = "rag-sources";

    /// <summary>The default every configurable usage shares.</summary>
    public const string DefaultBehavior =
        "The tenant preference, else the host binding Modules:storage:Bindings:{usage}, else Modules:storage:DefaultProvider, else storage-local.";

    /// <summary>
    /// A usage id the framework knows, with what it stores and who writes it, for administration screens and documentation.
    /// A usage that is not <paramref name="Configurable"/> names a storage area of the host that is bound to a local path by
    /// design; it is listed so the whole picture is visible, and a preference for it is refused.
    /// </summary>
    /// <param name="Usage">The usage id passed to the resolver (or the area name of a local-only area).</param>
    /// <param name="DisplayName">A short name for administration screens.</param>
    /// <param name="Description">What is stored or read through the usage.</param>
    /// <param name="WrittenBy">The component that writes and reads it.</param>
    /// <param name="Default">Where it goes when nothing is configured.</param>
    /// <param name="Configurable">Whether the usage resolves through <see cref="Application.IStorageUsageResolver"/>.</param>
    /// <param name="Reason">For a usage that is not configurable, why.</param>
    /// <param name="DeprecatedAlias">Whether the id is the deprecated former name of another usage.</param>
    public sealed record StorageUsageDescriptor(
        string Usage,
        string DisplayName,
        string Description,
        string WrittenBy,
        string Default,
        bool Configurable = true,
        string? Reason = null,
        bool DeprecatedAlias = false);

    /// <summary>The usages and storage areas the framework knows, in id order.</summary>
    public static IReadOnlyList<StorageUsageDescriptor> Known { get; } =
    [
        new(AgentFiles, "Agent files",
            "Files uploaded to an agent run and the files an external CLI agent produced.",
            "LocalAgentFileStore (upload endpoint, run attachments, CLI artifact collector)",
            "The agent workspace directory (Agent:WorkspaceDirectory), one private folder per tenant and user.",
            Configurable: false,
            Reason: "Tools and CLI processes read these files by path and the store keeps them for Runtime:Tools:UploadRetentionHours only, so they stay on the host disk."),
        new(ChannelMedia, "Channel media",
            "Media that messaging channel adapters download or write, such as WhatsApp attachments. Also read as a fallback for social-media.",
            "WhatsApp media downloader",
            DefaultBehavior,
            DeprecatedAlias: true),
        new(ChannelStore, "Channel store",
            "The durable inbox, outbox and processed-event record of a channel adapter that runs its blob-backed stores.",
            "WhatsApp blob stores",
            DefaultBehavior),
        new(CliSessions, "CLI sessions",
            "The sealed, resumable sessions of external CLI agents.",
            "CliSessionVault",
            "A sealed file next to the CLI workspace root.",
            Configurable: false,
            Reason: "The CLI process needs the unpacked directory on local disk while it runs; only the sealed copy rests, and it is removed with the workspace."),
        new(CliWorkspace, "CLI workspaces",
            "The working, home and temporary directories of an external CLI agent run.",
            "DefaultCliExecutionPlanFactory, CliWorkspaceJanitor",
            "Runtime:CliAgents:WorkspaceRoot, else a lari-cli-agents folder in the system temporary directory.",
            Configurable: false,
            Reason: "A child process works in the directory directly, so it must be a local path."),
        new(GeneratedMedia, "Generated media",
            "Speech, images, video and talking-avatar output that a host keeps after a generation provider returns it.",
            "Host code; the AvatarStudio sample",
            DefaultBehavior),
        new(RagSources, "Knowledge base sources",
            "The original files of documents uploaded to knowledge base collections, served only through the download route that checks access.",
            "ObjectStorageRagSourceFileStore (RAG upload and import)",
            DefaultBehavior),
        new(SocialMedia, "Social media",
            "Media that social adapters read to publish (Facebook Page, Instagram, TikTok, YouTube).",
            "Meta, Instagram, TikTok and YouTube publishing adapters",
            DefaultBehavior),
        new(ToolOutput, "Tool output",
            "Tool results longer than the inline limit, saved so the agent can read them back by line range.",
            "DefaultToolOutputMaterializer",
            "The agent workspace, under .lari-temp/tool-output, removed after Runtime:Tools:OutputRetentionHours.",
            Configurable: false,
            Reason: "The agent reads the result back with read_file, which resolves workspace paths."),
        new(UsageExport, "Usage export",
            "The Parquet files of the usage export: the usage ledger, the generation rows and the daily rollups, one folder per UTC day, with a manifest per day.",
            "UsageExportService (Lari.AI.Analytics.Parquet)",
            DefaultBehavior),
        new(UserMedia, "User media",
            "Per-user files that expire (default after 7 days) and that only their owner can read: attached images and media a host module produced for the user.",
            "ObjectStorageUserMediaStore (IUserMediaStore) and its expiry service",
            DefaultBehavior),
    ];

    /// <summary>The usages that resolve through the usage resolver.</summary>
    public static IEnumerable<StorageUsageDescriptor> Configurable => Known.Where(usage => usage.Configurable);

    /// <summary>Returns the descriptor of <paramref name="usage"/>, or <see langword="null"/> when the framework does not know it.</summary>
    public static StorageUsageDescriptor? Find(string? usage)
        => Known.FirstOrDefault(candidate => string.Equals(candidate.Usage, usage?.Trim(), StringComparison.Ordinal));

    private static readonly string[] SocialMediaAliases = [ChannelMedia];

    /// <summary>
    /// The deprecated names that <see cref="Application.StorageUsageResolver"/> also reads for
    /// <paramref name="usage"/>, in order of precedence. The alias is one way: the old name never resolves to the
    /// new one. A host-supplied resolver that wants the same compatibility reads this list.
    /// </summary>
    public static IReadOnlyList<string> GetLegacyAliases(string usage)
        => string.Equals(usage?.Trim(), SocialMedia, StringComparison.Ordinal) ? SocialMediaAliases : [];
}
