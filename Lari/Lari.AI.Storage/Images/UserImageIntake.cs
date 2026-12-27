using Lari.AI.Core.UserMedia.Domain;
using Lari.AI.Storage.Configuration;
using Lari.AI.Storage.Ports;

namespace Lari.AI.Storage.Images;

/// <summary>
/// The whole path of an image the user attaches: read within the size limit, decide the type from the bytes, check the structure,
/// animation and dimensions, re-encode, and store the result in the per-user media store with the source <see cref="Source"/>.
/// Nothing is stored unless every check passed. A put over the user's quota throws <see cref="UserMediaQuotaExceededException"/>.
/// </summary>
public sealed class UserImageIntake
{
    /// <summary>The source label of the stored record.</summary>
    public const string Source = "chat-upload";

    private readonly IUserMediaStore _store;
    private readonly IUserImageSanitizer _sanitizer;
    private readonly UserMediaOptions _options;

    /// <summary>Builds the intake.</summary>
    /// <param name="store">Where the cleaned image is stored.</param>
    /// <param name="sanitizer">Re-encodes the image.</param>
    /// <param name="options">Supplies <see cref="UserMediaOptions.MaxImageBytes"/>.</param>
    public UserImageIntake(IUserMediaStore store, IUserImageSanitizer sanitizer, UserMediaOptions options)
    {
        _store = store;
        _sanitizer = sanitizer;
        _options = options;
    }

    /// <summary>The largest accepted upload in bytes.</summary>
    public long MaxImageBytes => _options.MaxImageBytes;

    /// <summary>Runs the checks and stores the image. Throws <see cref="UserImageRejectedException"/> for a refused image.</summary>
    /// <param name="tenantId">The caller's tenant.</param>
    /// <param name="ownerUserId">The caller.</param>
    /// <param name="content">The uploaded bytes.</param>
    /// <param name="cancellationToken">Cancels the upload.</param>
    public async Task<UserMediaRecord> UploadAsync(
        string tenantId,
        string ownerUserId,
        Stream content,
        CancellationToken cancellationToken = default)
    {
        var bytes = await ReadLimitedAsync(content, _options.MaxImageBytes, cancellationToken).ConfigureAwait(false);
        var info = UserImageInspector.Inspect(bytes);
        var clean = await _sanitizer.SanitizeAsync(bytes, info.Format, cancellationToken).ConfigureAwait(false);
        return await _store.PutAsync(
            tenantId,
            ownerUserId,
            new UserMediaPutRequest(clean.ContentType, clean.Content.Length, Source, Width: clean.Width, Height: clean.Height),
            new MemoryStream(clean.Content, writable: false),
            cancellationToken).ConfigureAwait(false);
    }

    private static async Task<byte[]> ReadLimitedAsync(Stream content, long limit, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        while (true)
        {
            var read = await content.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            if (buffer.Length + read > limit)
            {
                throw new UserImageRejectedException(
                    UserImageRejectedException.TooLarge,
                    $"The image is larger than {limit / (1024.0 * 1024.0):0.#} MB.");
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }
}
