using System.Net.Http.Json;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using Lari.AI.Channels.Domain;
using Lari.AI.Channels.WhatsApp.Configuration;
using Microsoft.Extensions.Options;

namespace Lari.AI.Channels.WhatsApp.Infrastructure;

/// <summary>
/// Thin Graph API client for the WhatsApp Business Cloud API
/// (<c>POST /{GraphApiVersion}/{PhoneNumberId}/messages</c>). Version comes
/// from <see cref="WhatsAppOptions.GraphApiVersion"/> so deprecations are a
/// config change, not a code change.
/// </summary>
public sealed class WhatsAppCloudApiClient
{
    private static readonly JsonSerializerOptions ResponseJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private readonly HttpClient _httpClient;
    private readonly WhatsAppOptions _options;

    /// <summary>Creates the client over a pre-configured <see cref="HttpClient"/> (base address and timeout are set at registration).</summary>
    /// <param name="httpClient">The HTTP client used for all Graph API calls.</param>
    /// <param name="options">Source of the API version, phone number id and access token, read once at construction.</param>
    public WhatsAppCloudApiClient(HttpClient httpClient, IOptions<WhatsAppOptions> options)
    {
        _httpClient = httpClient;
        _options = options.Value;
    }

    /// <summary>Sends a free-form text message (link previews disabled).</summary>
    /// <param name="recipient">Recipient WhatsApp id (phone number).</param>
    /// <param name="text">Message body.</param>
    /// <param name="replyToMessageId">Provider id of the message being replied to, or <c>null</c>.</param>
    /// <param name="cancellationToken">Token to cancel the request.</param>
    /// <returns>The parsed Graph API response.</returns>
    /// <exception cref="WhatsAppCloudApiException">The API returned a non-success status.</exception>
    public async Task<WhatsAppSendResponse> SendTextAsync(
        string recipient,
        string text,
        string? replyToMessageId,
        CancellationToken cancellationToken)
    {
        object payload = new
        {
            messaging_product = "whatsapp",
            recipient_type = "individual",
            to = recipient,
            context = replyToMessageId is null
                ? null
                : new
                {
                    message_id = replyToMessageId
                },
            type = "text",
            text = new
            {
                preview_url = false,
                body = text
            }
        };

        return await SendAsync(payload, cancellationToken);
    }

    /// <summary>
    /// Sends a media message by media id. The <paramref name="caption"/> is only included for message
    /// types that support it (image, document, video).
    /// </summary>
    public async Task<WhatsAppSendResponse> SendMediaAsync(
        string recipient,
        string mediaId,
        ChannelMessageType type,
        string? caption,
        string? replyToMessageId,
        CancellationToken cancellationToken)
    {
        if (!TryGetMediaType(type, out var graphType))
        {
            throw new ArgumentException(
                $"Message type '{type}' cannot be sent as media.",
                nameof(type));
        }

        var media = new Dictionary<string, object?>
        {
            ["id"] = mediaId,
        };
        if (!string.IsNullOrWhiteSpace(caption)
            && type is ChannelMessageType.Image
                or ChannelMessageType.Document
                or ChannelMessageType.Video)
        {
            media["caption"] = caption;
        }

        object payload = new Dictionary<string, object?>
        {
            ["messaging_product"] = "whatsapp",
            ["recipient_type"] = "individual",
            ["to"] = recipient,
            ["context"] = replyToMessageId is null
                ? null
                : new
                {
                    message_id = replyToMessageId
                },
            ["type"] = graphType,
            [graphType] = media,
        };

        return await SendAsync(payload, cancellationToken);
    }

    /// <summary>
    /// Maps a <see cref="ChannelMessageType"/> to the Graph API message type
    /// that carries a media id. Returns false for types that cannot be sent as
    /// media by the MVP sender.
    /// </summary>
    public static bool TryGetMediaType(ChannelMessageType type, out string graphType)
    {
        graphType = type switch
        {
            ChannelMessageType.Audio => "audio",
            ChannelMessageType.Image => "image",
            ChannelMessageType.Document => "document",
            ChannelMessageType.Video => "video",
            ChannelMessageType.Sticker => "sticker",
            _ => string.Empty,
        };
        return graphType.Length > 0;
    }

    /// <summary>
    /// Sends an approved template message, required by
    /// Meta to message a user outside the 24-hour service window.
    /// <paramref name="language"/> falls back to
    /// <see cref="WhatsAppOptions.DefaultTemplateLanguage"/> when blank.
    /// </summary>
    public async Task<WhatsAppSendResponse> SendTemplateAsync(
        string recipient,
        string templateName,
        string? language,
        IReadOnlyCollection<string>? bodyParameters,
        IReadOnlyCollection<string>? headerParameters,
        string? replyToMessageId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(templateName))
        {
            throw new ArgumentException("A template name is required.", nameof(templateName));
        }

        var template = new Dictionary<string, object?>
        {
            ["name"] = templateName,
            ["language"] = new
            {
                policy = "deterministic",
                code = string.IsNullOrWhiteSpace(language) ? _options.DefaultTemplateLanguage : language,
            },
        };

        var components = new List<object>();
        if (headerParameters is { Count: > 0 })
        {
            components.Add(new
            {
                type = "header",
                parameters = headerParameters
                    .Select(p => (object)new { type = "text", text = p })
                    .ToArray(),
            });
        }

        if (bodyParameters is { Count: > 0 })
        {
            components.Add(new
            {
                type = "body",
                parameters = bodyParameters
                    .Select(p => (object)new { type = "text", text = p })
                    .ToArray(),
            });
        }

        if (components.Count > 0)
        {
            template["components"] = components.ToArray();
        }

        object payload = new Dictionary<string, object?>
        {
            ["messaging_product"] = "whatsapp",
            ["recipient_type"] = "individual",
            ["to"] = recipient,
            ["context"] = replyToMessageId is null
                ? null
                : new
                {
                    message_id = replyToMessageId
                },
            ["type"] = "template",
            ["template"] = template,
        };

        return await SendAsync(payload, cancellationToken);
    }

    /// <summary>
    /// Sends an interactive button message.
    /// <paramref name="bodyText"/> becomes the interactive body and
    /// <paramref name="buttons"/> the reply buttons (1..3, per Meta limits).
    /// </summary>
    public async Task<WhatsAppSendResponse> SendInteractiveAsync(
        string recipient,
        string bodyText,
        IReadOnlyCollection<ChannelInteractiveButton> buttons,
        string? replyToMessageId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(bodyText))
        {
            throw new ArgumentException("An interactive body text is required.", nameof(bodyText));
        }

        if (buttons is null || buttons.Count is < 1 or > 3)
        {
            throw new ArgumentException(
                "Interactive button messages require 1 to 3 buttons.",
                nameof(buttons));
        }

        object payload = new Dictionary<string, object?>
        {
            ["messaging_product"] = "whatsapp",
            ["recipient_type"] = "individual",
            ["to"] = recipient,
            ["context"] = replyToMessageId is null
                ? null
                : new
                {
                    message_id = replyToMessageId
                },
            ["type"] = "interactive",
            ["interactive"] = new Dictionary<string, object?>
            {
                ["type"] = "button",
                ["body"] = new
                {
                    text = bodyText
                },
                ["action"] = new
                {
                    buttons = buttons
                        .Select(b => (object)new
                        {
                            type = "reply",
                            reply = new
                            {
                                id = b.Id,
                                title = b.Title
                            }
                        })
                        .ToArray(),
                },
            },
        };

        return await SendAsync(payload, cancellationToken);
    }

    /// <summary>
    /// Resolves a media id to its temporary URL and metadata.
    /// </summary>
    public async Task<WhatsAppMediaInfo> ResolveMediaAsync(
        string mediaId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(mediaId))
        {
            throw new ArgumentException("A media id is required.", nameof(mediaId));
        }

        var endpoint =
            $"{GraphApiVersion.Require(_options.GraphApiVersion)}/" +
            $"{_options.PhoneNumberId}/media/{mediaId}";

        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        request.Headers.Authorization =
            new AuthenticationHeaderValue("Bearer", _options.AccessToken);

        using var response = await _httpClient.SendAsync(request, cancellationToken);
        var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            throw new WhatsAppCloudApiException(response.StatusCode, responseBody);
        }

        return JsonSerializer.Deserialize<WhatsAppMediaInfo>(responseBody, ResponseJsonOptions)
            ?? throw new InvalidOperationException("Invalid WhatsApp media metadata response.");
    }

    /// <summary>
    /// Downloads the media bytes behind the temporary URL returned by
    /// <see cref="ResolveMediaAsync"/>. The temporary URL
    /// also requires the access token. The download is refused with
    /// <see cref="WhatsAppMediaTooLargeException"/> when the declared
    /// Content-Length, or the streamed body, exceeds <paramref name="maxBytes"/>.
    /// The access token goes to <paramref name="url"/>, a value taken from an API response, so it must be an absolute
    /// <c>https</c> URL, or an <c>http</c> URL on the origin of the configured Graph base address (a local fake);
    /// anything else is refused with <see cref="ArgumentException"/> before a request is made.
    /// </summary>
    public async Task<byte[]> DownloadMediaAsync(
        string url,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            throw new ArgumentException("A media URL is required.", nameof(url));
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out var mediaUri) || !IsTrustedMediaUri(mediaUri))
        {
            throw new ArgumentException("The media URL must be an absolute https URL.", nameof(url));
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, mediaUri);
        request.Headers.Authorization =
            new AuthenticationHeaderValue("Bearer", _options.AccessToken);

        // Headers first: the body is only read after the declared size has been checked.
        using var response = await _httpClient.SendAsync(
            request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);
            throw new WhatsAppCloudApiException(response.StatusCode, responseBody);
        }

        if (response.Content.Headers.ContentLength is { } declaredLength && declaredLength > maxBytes)
        {
            throw new WhatsAppMediaTooLargeException(maxBytes);
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        var content = await BoundedStreamReader.ReadUpToAsync(stream, maxBytes, cancellationToken);
        return content ?? throw new WhatsAppMediaTooLargeException(maxBytes);
    }

    private bool IsTrustedMediaUri(Uri uri)
    {
        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            return false;
        }

        if (uri.Scheme == Uri.UriSchemeHttps)
        {
            return true;
        }

        var baseAddress = _httpClient.BaseAddress;
        return uri.Scheme == Uri.UriSchemeHttp
            && baseAddress is not null
            && baseAddress.Scheme == Uri.UriSchemeHttp
            && string.Equals(baseAddress.Host, uri.Host, StringComparison.OrdinalIgnoreCase)
            && baseAddress.Port == uri.Port;
    }

    private async Task<WhatsAppSendResponse> SendAsync(
        object payload,
        CancellationToken cancellationToken)
    {
        var endpoint =
            $"{GraphApiVersion.Require(_options.GraphApiVersion)}/" +
            $"{_options.PhoneNumberId}/messages";

        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);

        request.Headers.Authorization =
            new AuthenticationHeaderValue("Bearer", _options.AccessToken);

        request.Content = JsonContent.Create(payload);

        using var response = await _httpClient.SendAsync(
            request,
            cancellationToken);

        var responseBody = await response.Content.ReadAsStringAsync(
            cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            throw new WhatsAppCloudApiException(
                response.StatusCode,
                responseBody);
        }

        return JsonSerializer.Deserialize<WhatsAppSendResponse>(
                responseBody,
                ResponseJsonOptions)
            ?? throw new InvalidOperationException(
                "Invalid WhatsApp Cloud API response.");
    }
}

/// <summary>Parsed body of a successful send response.</summary>
/// <param name="MessagingProduct">Messaging product echoed by the API (<c>whatsapp</c>).</param>
/// <param name="Contacts">Recipients as resolved by the API.</param>
/// <param name="Messages">References to the created messages; the first id is the provider message id.</param>
public sealed record WhatsAppSendResponse(
    [property: JsonPropertyName("messaging_product")] string? MessagingProduct,
    IReadOnlyList<WhatsAppSendContact>? Contacts,
    IReadOnlyList<WhatsAppSendMessageRef>? Messages);

/// <summary>Recipient entry of a send response.</summary>
/// <param name="Input">The recipient value as submitted.</param>
/// <param name="WaId">The WhatsApp id the API resolved it to.</param>
public sealed record WhatsAppSendContact(
    [property: JsonPropertyName("input")] string? Input,
    [property: JsonPropertyName("wa_id")] string? WaId);

/// <summary>Message reference of a send response.</summary>
/// <param name="Id">Provider message id, used to correlate status webhooks.</param>
public sealed record WhatsAppSendMessageRef(
    [property: JsonPropertyName("id")] string? Id);

/// <summary>
/// Metadata returned by the Media API for a media id.
/// <see cref="Url"/> is a temporary, authenticated URL — never stored or
/// leaked into agent context.
/// </summary>
public sealed record WhatsAppMediaInfo(
    [property: JsonPropertyName("url")] string Url,
    [property: JsonPropertyName("mime_type")] string MimeType,
    [property: JsonPropertyName("file_size")] long? FileSizeBytes,
    [property: JsonPropertyName("id")] string? Id);
