using Lari.AI.Channels.Domain;
using Lari.AI.Channels.WhatsApp.Configuration;
using Lari.AI.Storage.Application;
using Lari.AI.Storage.Domain;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Lari.AI.Channels.WhatsApp.Infrastructure;

/// <summary>
/// Downloads inbound media attachments: resolves the
/// transport <c>media_id</c> via the Media API, validates the size against
/// <see cref="WhatsAppOptions.MaxMediaSizeBytes"/>, downloads the bytes with
/// the access token, stores them in <see cref="Lari.AI.Storage.Ports.IObjectStorage"/> via
/// <see cref="IStorageUsageResolver"/> (usage = <c>channel-media</c>), and
/// returns the attachment with an internal reference id. Best-effort: any
/// failure or over-size keeps the original attachment (with the Meta
/// <c>media_id</c>) and never blocks the conversation. Each skipped attachment
/// is logged with the reason. The temporary Meta URL is never stored or leaked
/// into agent context.
/// </summary>
public sealed class WhatsAppMediaDownloader(
    WhatsAppCloudApiClient client,
    IStorageUsageResolver storageResolver,
    IOptions<WhatsAppOptions> options,
    ILogger<WhatsAppMediaDownloader>? logger = null)
{
    private const string StorageUsage = StorageUsages.ChannelMedia;
    private const string InternalIdPrefix = "lari-media:";

    // The storage key cannot contain a colon (storage-local rejects it, and Windows file names cannot hold one),
    // so the object is stored under "lari-media/<guid>" while the attachment id keeps the "lari-media:<guid>" form.
    private const string StorageKeyPrefix = "lari-media/";

    private readonly WhatsAppCloudApiClient _client = client;
    private readonly IStorageUsageResolver _storageResolver = storageResolver;
    private readonly WhatsAppOptions _options = options.Value;
    private readonly ILogger<WhatsAppMediaDownloader> _logger =
        logger ?? NullLogger<WhatsAppMediaDownloader>.Instance;

    /// <summary>Resolves every attachment of an inbound message; failures keep the original attachment (see the type remarks).</summary>
    /// <param name="message">The inbound message.</param>
    /// <param name="tenantId">Tenant whose storage receives the downloaded media.</param>
    /// <param name="cancellationToken">Token to cancel the downloads.</param>
    /// <returns>One attachment per input attachment, in order; empty when the message has none.</returns>
    public async Task<IReadOnlyCollection<ChannelAttachment>> ResolveAttachmentsAsync(
        InboundChannelMessage message,
        string tenantId,
        CancellationToken cancellationToken)
    {
        if (message.Attachments is not { Count: > 0 } attachments)
        {
            return [];
        }

        var resolved = new List<ChannelAttachment>(attachments.Count);
        foreach (var attachment in attachments)
        {
            resolved.Add(await ResolveAsync(attachment, tenantId, cancellationToken));
        }

        return resolved;
    }

    private async Task<ChannelAttachment> ResolveAsync(
        ChannelAttachment attachment,
        string tenantId,
        CancellationToken cancellationToken)
    {
        if (attachment.Id.StartsWith(InternalIdPrefix, StringComparison.Ordinal))
        {
            return attachment;
        }

        try
        {
            var info = await _client.ResolveMediaAsync(attachment.Id, cancellationToken);
            if (info.FileSizeBytes is { } fileSize && fileSize > _options.MaxMediaSizeBytes)
            {
                return attachment;
            }

            // the reported file_size can understate or be absent, so the limit is
            // enforced on the declared Content-Length and on the streamed bytes by the client.
            var content = await _client.DownloadMediaAsync(info.Url, _options.MaxMediaSizeBytes, cancellationToken);

            var storage = await _storageResolver.ResolveAsync(StorageUsage, tenantId, cancellationToken);
            var mediaGuid = Guid.NewGuid().ToString("N");
            var internalId = InternalIdPrefix + mediaGuid;
            var storedObject = new StoredObject(
                StorageKeyPrefix + mediaGuid,
                content,
                string.IsNullOrWhiteSpace(info.MimeType) ? attachment.MimeType : info.MimeType,
                content.Length,
                attachment.FileName);

            await storage.PutAsync(storedObject, cancellationToken);

            return attachment with { Id = internalId };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            // Best-effort: the conversation continues with the original attachment, but the
            // reason for skipping the media is recorded instead of being dropped silently.
            _logger.LogWarning(
                exception,
                "Skipping inbound WhatsApp media {MediaId}; the original attachment is kept.",
                attachment.Id);
            return attachment;
        }
    }
}
