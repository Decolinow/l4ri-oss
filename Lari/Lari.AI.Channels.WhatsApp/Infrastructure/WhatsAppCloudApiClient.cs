using System.Net.Http.Json;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Lari.AI.Channels.Domain;
using Lari.AI.Channels.WhatsApp.Configuration;
using Microsoft.Extensions.Options;

namespace Lari.AI.Channels.WhatsApp.Infrastructure;

/// <summary>
/// Thin Graph API client for the WhatsApp Business Cloud API
/// (<c>POST /{GraphApiVersion}/{PhoneNumberId}/messages</c>). Version comes
/// from <see cref="WhatsAppOptions.GraphApiVersion"/> so deprecations are a
/// config change, not a code change.
/// A recipient that is a business-scoped user id (the contact's phone is unknown) is sent in <c>recipient</c> instead of <c>to</c>,
/// see https://developers.facebook.com/documentation/business-messaging/whatsapp/business-scoped-user-ids/.
/// </summary>
public sealed partial class WhatsAppCloudApiClient
{
    private static readonly JsonSerializerOptions ResponseJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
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

    /// <summary>A client over the same connection that calls as the given number.</summary>
    internal WhatsAppCloudApiClient For(WhatsAppAccount account)
        => new(_httpClient, Options.Create(new WhatsAppOptions
        {
            GraphApiVersion = account.GraphApiVersion ?? _options.GraphApiVersion,
            PhoneNumberId = account.PhoneNumberId,
            AccessToken = account.AccessToken,
            DefaultTemplateLanguage = _options.DefaultTemplateLanguage
        }));

    /// <summary>Sends a free-form text message (link previews disabled).</summary>
    /// <param name="recipient">Recipient phone number, or business-scoped user id when the phone is unknown.</param>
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
        var payload = Envelope(recipient, replyToMessageId, "text");
        payload["text"] = new
        {
            preview_url = false,
            body = text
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

        var payload = Envelope(recipient, replyToMessageId, graphType);
        payload[graphType] = media;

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

        var payload = Envelope(recipient, replyToMessageId, "template");
        payload["template"] = template;

        return await SendAsync(payload, cancellationToken);
    }

    /// <summary>
    /// Sends an interactive button message.
    /// <paramref name="bodyText"/> becomes the interactive body and
    /// <paramref name="buttons"/> the reply buttons.
    /// </summary>
    /// <exception cref="ArgumentException">The message breaks a Meta limit (see <see cref="WhatsAppInteractiveLimits"/>); nothing is sent.</exception>
    public async Task<WhatsAppSendResponse> SendInteractiveAsync(
        string recipient,
        string bodyText,
        IReadOnlyCollection<ChannelInteractiveButton> buttons,
        string? replyToMessageId,
        CancellationToken cancellationToken)
    {
        ThrowIfInvalid(WhatsAppInteractiveLimits.CheckButtons(bodyText, buttons), nameof(buttons));

        return await SendInteractivePayloadAsync(
            recipient,
            "button",
            bodyText,
            new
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
            replyToMessageId,
            cancellationToken);
    }

    /// <summary>Sends an interactive list message (one section).</summary>
    /// <exception cref="ArgumentException">The message breaks a Meta limit (see <see cref="WhatsAppInteractiveLimits"/>); nothing is sent.</exception>
    public async Task<WhatsAppSendResponse> SendListAsync(
        string recipient,
        string bodyText,
        ChannelInteractiveList list,
        string? replyToMessageId,
        CancellationToken cancellationToken)
    {
        ThrowIfInvalid(WhatsAppInteractiveLimits.CheckList(bodyText, list), nameof(list));

        var section = new Dictionary<string, object?>
        {
            ["rows"] = list.Rows
                .Select(row =>
                {
                    var item = new Dictionary<string, object?> { ["id"] = row.Id, ["title"] = row.Title };
                    if (!string.IsNullOrWhiteSpace(row.Description))
                    {
                        item["description"] = row.Description;
                    }

                    return item;
                })
                .ToArray(),
        };
        section["title"] = string.IsNullOrWhiteSpace(list.SectionTitle) ? list.ButtonText : list.SectionTitle;

        return await SendInteractivePayloadAsync(
            recipient,
            "list",
            bodyText,
            new { button = list.ButtonText, sections = new[] { section } },
            replyToMessageId,
            cancellationToken);
    }

    /// <summary>Sends an interactive message with one button that opens a web address (<c>cta_url</c>).</summary>
    /// <exception cref="ArgumentException">The message breaks a Meta limit (see <see cref="WhatsAppInteractiveLimits"/>); nothing is sent.</exception>
    public async Task<WhatsAppSendResponse> SendLinkAsync(
        string recipient,
        string bodyText,
        ChannelInteractiveLink link,
        string? replyToMessageId,
        CancellationToken cancellationToken)
    {
        ThrowIfInvalid(WhatsAppInteractiveLimits.CheckLink(bodyText, link), nameof(link));

        return await SendInteractivePayloadAsync(
            recipient,
            "cta_url",
            bodyText,
            new { name = "cta_url", parameters = new { display_text = link.Title, url = link.Url } },
            replyToMessageId,
            cancellationToken);
    }

    /// <summary>
    /// Whether the value is a business-scoped user id: a country code, a period and up to 128 letters or digits, with <c>ENT.</c>
    /// before them for a parent id. A phone number has no letters or periods.
    /// </summary>
    public static bool IsBusinessScopedUserId(string recipient) => BusinessScopedUserIdPattern().IsMatch(recipient);

    [GeneratedRegex(@"^[A-Z]{2}\.(ENT\.)?[A-Za-z0-9]{1,128}\z")]
    private static partial Regex BusinessScopedUserIdPattern();

    private static Dictionary<string, object?> Envelope(string recipient, string? replyToMessageId, string type)
        => new()
        {
            ["messaging_product"] = "whatsapp",
            ["recipient_type"] = "individual",
            [IsBusinessScopedUserId(recipient) ? "recipient" : "to"] = recipient,
            ["context"] = replyToMessageId is null
                ? null
                : new
                {
                    message_id = replyToMessageId
                },
            ["type"] = type,
        };

    private static void ThrowIfInvalid(string? problem, string parameterName)
    {
        if (problem is not null)
        {
            throw new ArgumentException(problem, parameterName);
        }
    }

    private async Task<WhatsAppSendResponse> SendInteractivePayloadAsync(
        string recipient,
        string interactiveType,
        string bodyText,
        object action,
        string? replyToMessageId,
        CancellationToken cancellationToken)
    {
        var payload = Envelope(recipient, replyToMessageId, "interactive");
        payload["interactive"] = new Dictionary<string, object?>
        {
            ["type"] = interactiveType,
            ["body"] = new
            {
                text = bodyText
            },
            ["action"] = action,
        };

        return await SendAsync(payload, cancellationToken);
    }

    /// <summary>Uploads a media file and returns its media id, which a media message then refers to.</summary>
    /// <exception cref="WhatsAppCloudApiException">The API returned a non-success status.</exception>
    public async Task<string> UploadMediaAsync(
        byte[] content,
        string mimeType,
        string fileName,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(content);
        var endpoint =
            $"{GraphApiVersion.Require(_options.GraphApiVersion)}/" +
            $"{_options.PhoneNumberId}/media";

        using var file = new ByteArrayContent(content);
        file.Headers.ContentType = MediaTypeHeaderValue.Parse(mimeType);
        using var form = new MultipartFormDataContent
        {
            { new StringContent("whatsapp"), "messaging_product" },
            { new StringContent(mimeType), "type" },
            { file, "file", fileName }
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = form };
        request.Headers.Authorization =
            new AuthenticationHeaderValue("Bearer", _options.AccessToken);

        using var response = await _httpClient.SendAsync(request, cancellationToken);
        var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new WhatsAppCloudApiException(response.StatusCode, responseBody);
        }

        using var document = JsonDocument.Parse(responseBody);
        return document.RootElement.TryGetProperty("id", out var id) && id.GetString() is { Length: > 0 } mediaId
            ? mediaId
            : throw new InvalidOperationException("Invalid WhatsApp media upload response.");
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
            $"{mediaId}?phone_number_id={_options.PhoneNumberId}";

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
