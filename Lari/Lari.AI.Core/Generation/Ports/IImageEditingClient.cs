using Lari.AI.Core.Generation.Domain;

namespace Lari.AI.Core.Generation.Ports;

/// <summary>Optional editing capability exposed by image providers.</summary>
public interface IImageEditingClient
{
    /// <summary>Edits the image and returns the result.</summary>
    Task<ImageGenerationResult> EditAsync(
        ImageEditRequest request,
        CancellationToken cancellationToken = default);
}
