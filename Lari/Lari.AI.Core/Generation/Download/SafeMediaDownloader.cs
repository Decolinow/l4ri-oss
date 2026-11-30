using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Lari.AI.Core.Generation.Download;

/// <summary>What a downloaded file must be.</summary>
public enum MediaKind
{
    /// <summary>An MP4 video, capped by <see cref="SafeMediaDownloadPolicy.MaxBytes"/>.</summary>
    Video,

    /// <summary>A PNG, JPEG or WebP image, capped by <see cref="SafeMediaDownloadPolicy.MaxAuxiliaryBytes"/>.</summary>
    Image,

    /// <summary>An SRT subtitle file, capped by <see cref="SafeMediaDownloadPolicy.MaxAuxiliaryBytes"/>.</summary>
    Subtitle
}

/// <summary>A downloaded file.</summary>
/// <param name="Content">The file bytes.</param>
/// <param name="ContentType">The media type of the validated content (from its signature or text form, never from a response header).</param>
public sealed record DownloadedMedia(byte[] Content, string ContentType);

/// <summary>Limits and allowlist applied by <see cref="SafeMediaDownloader"/>.</summary>
/// <param name="ProviderLabel">Name used in error messages, for example the provider name.</param>
/// <param name="AllowedHosts">Allowed hosts; an entry matches the host itself and its subdomains.</param>
/// <param name="MaxBytes">Size cap for videos.</param>
/// <param name="MaxAuxiliaryBytes">Size cap for images and subtitles (also bounded by <paramref name="MaxBytes"/>).</param>
public sealed record SafeMediaDownloadPolicy(
    string ProviderLabel,
    IReadOnlyList<string> AllowedHosts,
    long MaxBytes,
    long MaxAuxiliaryBytes = SafeMediaDownloadPolicy.DefaultMaxAuxiliaryBytes)
{
    /// <summary>The default cap for images and subtitles.</summary>
    public const long DefaultMaxAuxiliaryBytes = 10_000_000;
}

/// <summary>
/// Downloads a result file whose URL came from a response body. Only https URLs on an allowlisted host are fetched,
/// never an IP literal, the request carries no credentials unless the caller supplies <c>authorizeRequest</c> (called
/// for every request after the URL passed the checks, so it can add a header only for the provider host), at most one redirect is followed (and checked with the
/// same rules), the size is capped while reading, and the file must look like its kind.
/// </summary>
public sealed partial class SafeMediaDownloader(
    SafeMediaDownloadPolicy policy,
    HttpClient httpClient,
    Action<HttpRequestMessage>? authorizeRequest = null)
{
    private const int MaxRedirects = 1;

    /// <summary>Downloads <paramref name="uri"/> and validates it as <paramref name="kind"/>.</summary>
    public async Task<DownloadedMedia> DownloadAsync(
        Uri uri, MediaKind kind = MediaKind.Video, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(uri);
        var label = policy.ProviderLabel;
        var limit = kind == MediaKind.Video ? policy.MaxBytes : Math.Min(policy.MaxAuxiliaryBytes, policy.MaxBytes);
        var current = uri;
        for (var redirects = 0; ; redirects++)
        {
            EnsureAllowed(current);
            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            authorizeRequest?.Invoke(request);
            using var response = await httpClient.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);

            if (IsRedirect(response.StatusCode))
            {
                var location = response.Headers.Location
                    ?? throw new InvalidDataException($"{label} answered a download with a redirect and no location.");
                if (redirects >= MaxRedirects)
                {
                    throw new InvalidDataException($"{label} download redirected more than once.");
                }

                current = location.IsAbsoluteUri ? location : new Uri(current, location);
                continue;
            }

            if (!response.IsSuccessStatusCode)
            {
                throw new HttpRequestException($"{label} output download failed ({(int)response.StatusCode}).");
            }

            if (response.Content.Headers.ContentLength is { } declared && declared > limit)
            {
                throw MaxDownloadExceeded(limit);
            }

            var bytes = await ReadBoundedAsync(response.Content, limit, cancellationToken).ConfigureAwait(false);
            var contentType = response.Content.Headers.ContentType?.MediaType;
            Validate(kind, bytes, contentType);
            return new DownloadedMedia(bytes, ContentTypeOf(kind, bytes));
        }
    }

    private static bool IsRedirect(HttpStatusCode status)
        => status is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect;

    private void Validate(MediaKind kind, byte[] bytes, string? contentType)
    {
        var valid = kind switch
        {
            MediaKind.Video => HasMp4Signature(bytes),
            MediaKind.Image => HasImageSignature(bytes),
            _ => contentType is null or "application/x-subrip" or "text/plain" && IsSrt(bytes)
        };
        if (!valid)
        {
            throw new InvalidDataException(
                $"{policy.ProviderLabel} returned a file that is not a valid {kind.ToString().ToLowerInvariant()}.");
        }
    }

    // The type comes from what was validated, so a server header cannot relabel the file.
    private static string ContentTypeOf(MediaKind kind, byte[] b) => kind switch
    {
        MediaKind.Video => "video/mp4",
        MediaKind.Image => b[0] == 0x89 ? "image/png" : b[0] == 0xFF ? "image/jpeg" : "image/webp",
        _ => "application/x-subrip"
    };

    // SubRip text: strict UTF-8 without control characters, starting with a cue (an index line, then a time line).
    private static bool IsSrt(byte[] bytes)
    {
        if (bytes.Length == 0)
        {
            return false;
        }

        string text;
        try
        {
            text = new UTF8Encoding(false, true).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return false;
        }

        text = text.TrimStart('\uFEFF');
        if (text.Any(c => char.IsControl(c) && c is not ('\t' or '\r' or '\n')))
        {
            return false;
        }

        var lines = text.Split('\n').Select(line => line.TrimEnd('\r')).SkipWhile(line => line.Length == 0).Take(2).ToArray();
        return lines.Length == 2 && SrtIndex().IsMatch(lines[0].Trim()) && SrtTimeLine().IsMatch(lines[1].Trim());
    }

    [GeneratedRegex(@"^\d{1,9}$")]
    private static partial Regex SrtIndex();

    [GeneratedRegex(@"^\d{1,3}:\d{2}:\d{2}[,.]\d{3}\s+-->\s+\d{1,3}:\d{2}:\d{2}[,.]\d{3}(\s.*)?$")]
    private static partial Regex SrtTimeLine();

    private void EnsureAllowed(Uri uri)
    {
        var allowed = uri.Scheme == Uri.UriSchemeHttps
            && !IsIpLiteral(uri)
            && policy.AllowedHosts.Any(entry => HostMatches(uri.IdnHost, entry));
        if (!allowed)
        {
            throw new InvalidDataException(
                $"{policy.ProviderLabel} returned an output URL that is not allowed ({uri.Scheme}://{uri.Host}).");
        }
    }

    private static bool IsIpLiteral(Uri uri)
        => uri.HostNameType is UriHostNameType.IPv4 or UriHostNameType.IPv6
            || IPAddress.TryParse(uri.Host.Trim('[', ']'), out _);

    private static bool HostMatches(string host, string allowedEntry)
    {
        var entry = allowedEntry.Trim().TrimStart('.');
        return entry.Length > 0
            && (string.Equals(host, entry, StringComparison.OrdinalIgnoreCase)
                || host.EndsWith("." + entry, StringComparison.OrdinalIgnoreCase));
    }

    private async Task<byte[]> ReadBoundedAsync(HttpContent content, long limit, CancellationToken cancellationToken)
    {
        // Undeclared lengths (chunked transfer) are enforced on the streamed byte count.
        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[81_920];
        while (true)
        {
            var read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            if (buffer.Length + read > limit)
            {
                throw MaxDownloadExceeded(limit);
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    // An MP4 file starts with a box size (4 bytes) followed by the box type "ftyp".
    private static bool HasMp4Signature(byte[] b)
        => b.Length >= 12 && b[4] == (byte)'f' && b[5] == (byte)'t' && b[6] == (byte)'y' && b[7] == (byte)'p';

    private static bool HasImageSignature(byte[] b)
        => b.Length >= 12
            && ((b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47)
                || (b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF)
                || (b[0] == (byte)'R' && b[1] == (byte)'I' && b[2] == (byte)'F' && b[3] == (byte)'F'
                    && b[8] == (byte)'W' && b[9] == (byte)'E' && b[10] == (byte)'B' && b[11] == (byte)'P'));

    private InvalidDataException MaxDownloadExceeded(long limit)
        => new($"{policy.ProviderLabel} output exceeds the maximum download size of {limit} bytes.");
}
