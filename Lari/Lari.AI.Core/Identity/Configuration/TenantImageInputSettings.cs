namespace Lari.AI.Core.Identity.Configuration;

/// <summary>How an image a user attaches to a chat message reaches the agent.</summary>
public enum ImageInputMode
{
    /// <summary>
    /// The pixels go straight to the chat model of the run when it can view images; otherwise the agent is told it cannot see them.
    /// This is the behaviour of a tenant that never changed the setting.
    /// </summary>
    Native = 0,

    /// <summary>
    /// A vision model describes each attached image once, and the description is put in the conversation as text. The chat model never
    /// receives the pixels, so the run can use any model, and every attached image is sent to the vision provider automatically.
    /// </summary>
    DescribeOnAttach = 1,

    /// <summary>
    /// Nothing is sent to a provider when an image is attached: the agent only learns that the image exists and may call
    /// <c>analyze_image</c> when it decides it needs to see it.
    /// </summary>
    ToolOnly = 2
}

/// <summary>
/// Tenant-level controls for attached images: whether they are described automatically or only on the agent's request, and which
/// vision model does it.
/// </summary>
public sealed record TenantImageInputSettings
{
    /// <summary>Longest client or model name accepted.</summary>
    public const int MaxNameLength = 128;

    /// <summary>How an attached image reaches the agent. Defaults to <see cref="ImageInputMode.Native"/>.</summary>
    public ImageInputMode Mode { get; init; } = ImageInputMode.Native;

    /// <summary>
    /// The registered chat client that analyzes images for <see cref="ImageInputMode.DescribeOnAttach"/> and for <c>analyze_image</c>.
    /// <c>null</c> uses the client of the run.
    /// </summary>
    public string? VisionClientName { get; init; }

    /// <summary>The model that analyzes images. <c>null</c> uses the model of the run, or the default model of <see cref="VisionClientName"/>.</summary>
    public string? VisionModelId { get; init; }

    /// <summary>Checks the values; the message names the first invalid field.</summary>
    public bool TryValidate(out string? error)
    {
        if (!Enum.IsDefined(Mode))
        {
            error = "mode must be Native, DescribeOnAttach or ToolOnly.";
            return false;
        }

        if (VisionClientName is { Length: > MaxNameLength } || VisionModelId is { Length: > MaxNameLength })
        {
            error = $"visionClientName and visionModelId must be at most {MaxNameLength} characters.";
            return false;
        }

        error = null;
        return true;
    }
}
