using Lari.AI.Core.Providers.Domain;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Providers.GoogleGemini.Chat;
using Lari.AI.Providers.GoogleGemini.Configuration;
using Lari.AI.Providers.GoogleGemini.Exceptions;
using Lari.AI.Providers.GoogleGemini.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Lari.AI.Providers.GoogleGemini.Media;

/// <summary>
/// The model list of the <c>google-gemini-media</c> module: the Gemini API model list (<c>GET /v1beta/models</c>) sorted into
/// kinds (image, video, speech, music, embedding, chat), read with the tenant's own key and cached per credential like the
/// chat module's list.
/// </summary>
public sealed class GeminiMediaModelCatalog(
    IHttpClientFactory httpClientFactory,
    IOptions<GeminiHostPolicy>? hostPolicy = null,
    GeminiModelCatalogCache? cache = null) : IMediaModelCatalog
{
    /// <summary>Module name served by this catalog: <c>google-gemini-media</c>.</summary>
    public string ModuleName => GeminiOptions.ModuleName;

    /// <inheritdoc/>
    /// <remarks>Reads the list with the tenant's own key from <paramref name="config"/>; a <see langword="null"/> kind lists the media kinds (everything except chat and embedding); service failures are thrown as <see cref="Lari.AI.Core.Shared.Errors.LariException"/>. Results are cached per credential when a <see cref="GeminiModelCatalogCache"/> was supplied.</remarks>
    public async Task<IReadOnlyList<LariModelInfo>> ListModelsAsync(
        IReadOnlyDictionary<string, string> config, string? kind, CancellationToken cancellationToken = default)
    {
        var options = GeminiOptionsBuilder.Build(config, hostPolicy?.Value);
        var sender = new GeminiRequestSender(options, httpClientFactory.CreateClient(GeminiMediaServiceExtensions.HttpClientName));
        try
        {
            return await new GeminiModelCatalog(options, sender, cache).ListByKindAsync(kind, cancellationToken).ConfigureAwait(false);
        }
        catch (GeminiException error)
        {
            throw GeminiChatErrors.ToLari(error);
        }
    }
}
