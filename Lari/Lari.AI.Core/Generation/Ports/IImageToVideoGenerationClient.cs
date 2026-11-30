using Lari.AI.Core.Generation.Domain;

namespace Lari.AI.Core.Generation.Ports;

/// <summary>Optional image-conditioned video capability.</summary>
public interface IImageToVideoGenerationClient
{
    /// <summary>Generates a video from the image in the request.</summary>
    Task<VideoGenerationResult> GenerateFromImageAsync(
        VideoImageGenerationRequest request,
        CancellationToken cancellationToken = default);
}
