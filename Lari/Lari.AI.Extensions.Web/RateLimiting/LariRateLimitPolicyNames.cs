namespace Lari.AI.Extensions.Web;

/// <summary>
/// Names of generic rate-limit policies required by LARI Web API controllers.
/// The host registers and configures the policies before mapping controllers.
/// </summary>
public static class LariRateLimitPolicyNames
{
    /// <summary><c>lari-auth</c>: authentication endpoints; partitioned by client address, fixed one-minute window, limit <see cref="LariRateLimitingOptions.AuthPermitPerMinute"/>.</summary>
    public const string AuthPolicy = "lari-auth";
    /// <summary><c>lari-runs</c>: starting a run; partitioned by tenant and user, sliding one-minute window, limit <see cref="LariRateLimitingOptions.RunsPermitPerMinute"/>.</summary>
    public const string RunsPolicy = "lari-runs";
    /// <summary><c>lari-fileupload</c>: file and RAG document uploads; partitioned by tenant and user, sliding one-minute window, fixed limit of 10 (not configurable).</summary>
    public const string FileUploadPolicy = "lari-fileupload";
    /// <summary><c>lari-media-upload</c>: chat image uploads (<c>POST api/lari/media/uploads</c>); partitioned by tenant and user, sliding one-minute window, fixed limit of 10 (not configurable).</summary>
    public const string MediaUploadPolicy = "lari-media-upload";
    /// <summary><c>lari-rag-description</c>: RAG description generation; partitioned by tenant and user, sliding one-minute window, fixed limit of 5 (not configurable).</summary>
    public const string RagDescriptionPolicy = "lari-rag-description";
    /// <summary><c>lari-memory-graph</c>: memory-graph reads; partitioned by tenant and user, sliding one-minute window, limit <see cref="LariRateLimitingOptions.MemoryGraphPermitPerMinute"/>.</summary>
    public const string MemoryGraphPolicy = "lari-memory-graph";
    /// <summary><c>lari-memory-graph-write</c>: memory-graph retries and extraction previews; partitioned by tenant and user, sliding one-minute window, limit <see cref="LariRateLimitingOptions.MemoryGraphWritePermitPerMinute"/>.</summary>
    public const string MemoryGraphWritePolicy = "lari-memory-graph-write";
}
