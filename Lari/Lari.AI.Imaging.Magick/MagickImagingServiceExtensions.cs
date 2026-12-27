using Lari.AI.Storage.Images;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Lari.AI.Imaging.Magick;

/// <summary>Registration of the Magick.NET image sanitizer.</summary>
public static class MagickImagingServiceExtensions
{
    /// <summary>
    /// Registers <see cref="MagickUserImageSanitizer"/> as the <see cref="IUserImageSanitizer"/>. With the user media store
    /// (<c>AddLariUserMedia</c>) this turns on image attachments in chat: the upload route and the <c>imageUpload</c> flag of
    /// <c>GET api/lari/chat/limits</c>.
    /// </summary>
    /// <param name="services">The service collection.</param>
    public static IServiceCollection AddLariMagickImageSanitizer(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton<IUserImageSanitizer, MagickUserImageSanitizer>();
        return services;
    }
}
