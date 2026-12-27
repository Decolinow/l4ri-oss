# Chat image attachments

← [Runtime](index.md) · [Documentation home](../README.md)

A user can attach an image (PNG, JPEG or
WebP) to a chat message. The image is checked and cleaned by the host, kept in the [user media store](../storage/user-media.md) and
given to the agent as a **reference**; a model that can view images also receives the picture itself
([images sent to the model](#images-sent-to-the-model)). Text attachments
(`POST api/fileupload/parse`) do not change and never receive images.

## What happens

1. The chat reads `imageUpload` from [`GET api/lari/chat/limits`](../api/index.md#get-apilarichatlimits). When it says `enabled`, the
   file picker also accepts `image/png`, `image/jpeg` and `image/webp`, and the client limit is the server's `maxBytes`.
2. The chat sends the image to [`POST api/lari/media/uploads`](../api/index.md#post-apilarimediauploads) and shows a thumbnail chip
   with a remove button. The answer carries a `mediaId`.
3. The chat sends `mediaIds` with the message ([`POST api/lari/runs`](../api/index.md#post-apilariruns)). The host checks every id,
   keeps a `MediaReference` on the run and tells a native agent about it. A message with only an image is valid.
4. A host tool that needs the pixels asks `IRunMediaReferences` for the reference and opens the bytes with `IUserMediaStore`.

## The upload pipeline

The route reads the body into memory (at most `Lari:UserMedia:MaxImageBytes`, 10 MB by default) and then runs these steps. Every
step before the last one happens before the pixels are decoded and before anything is stored.

| Step | Where | Rule |
| --- | --- | --- |
| 1. Size | `UserImageIntake` | Refused with `413 image_too_large` past the limit, while reading, not after. |
| 2. Type | `UserImageInspector` | The first bytes decide: PNG (`89 50 4E 47 0D 0A 1A 0A`), JPEG (`FF D8 FF`), WebP (`RIFF....WEBP`). The file name, the extension and the client `Content-Type` are not read. |
| 3. Structure and size of the picture | `UserImageInspector` | The headers are parsed by the host's own code: the width and height come from the PNG `IHDR`, the JPEG start-of-frame or the WebP `VP8 `, `VP8L` or `VP8X` chunk. The chunk and segment structure is walked to its end. Bytes after the image (after `IEND`, after the JPEG end marker, beyond the RIFF size) refuse the file. |
| 4. Animation | `UserImageInspector` | An `acTL` chunk (animated PNG) or a WebP animation flag, `ANIM` or `ANMF` chunk refuses the file. |
| 5. Dimensions | `UserImageInspector` | Shorter side at least 256 px and longer side at most 4096 px. Checked from the header, so an image that declares a huge size is refused without decoding. |
| 6. Re-encode | `IUserImageSanitizer` | The image is decoded in the sniffed format only (its size already bounded by the header check), turned upright by its orientation tag, and written again with no metadata (no EXIF, GPS, XMP, ICC text or text chunks). The stored size, type and dimensions are those of the new file. |
| 7. Store | `IUserMediaStore` | `PutAsync` with the source `chat-upload` and the re-encoded bytes. Over the quota: `413 user_media_quota_exceeded`, nothing stored. |

The sniffing and the structure checks are plain managed code in `Lari.AI.Storage` and have no dependency. Only step 6 needs an
imaging library, so it is a port, `IUserImageSanitizer`, with an optional adapter package.

## The image library

`Lari.AI.Imaging.Magick` implements `IUserImageSanitizer` with [Magick.NET](https://github.com/dlemstra/Magick.NET)
(`Magick.NET-Q8-AnyCPU`, Apache-2.0, it wraps ImageMagick, Apache-2.0 style licence). It ships the native libraries for Windows,
Linux (glibc and musl) and macOS, so a container needs no extra package. It is the only project that references it, like
`Lari.AI.Ocr.Tesseract` is for OCR. No other image library was in the repository. SixLabors ImageSharp was not chosen because its
current licence is not plain Apache-2.0 or MIT.

```csharp
services.AddLariUserMedia(configuration);            // the store
services.AddLariMagickImageSanitizer();              // the image library; without it image upload stays off
```

A host that does not register an `IUserImageSanitizer` keeps today's behavior: the upload route answers `501`, `GET
api/lari/chat/limits` reports `imageUpload.enabled: false`, and `mediaIds` is refused with `400 media_not_configured` when the
media store is missing too. The reference host registers both.

## The reference on the run

`CreateRunRequest.MediaIds` is an optional list (at most 4 distinct ids). Before the run is stored, for every id the host asks
`IUserMediaStore.GetRecordAsync(tenant, caller, id)`. A record that is not the caller's, or does not exist, answers `400
media_not_found` (the same answer for both); an expired or deleted one answers `400 media_not_available`; a request with more than
4 ids answers `400 media_limit_exceeded`. Nothing is written for a refused request.

An accepted id becomes a `MediaReference` (`Lari.AI.Core.UserMedia.Domain`):

```csharp
public sealed record MediaReference(
    string MediaId, string Kind, string ContentType, long SizeBytes,
    int? Width, int? Height, DateTimeOffset ExpiresAt);
```

`Kind` is `image`, `video`, `audio` or `file`, taken from the content type. The list is kept on the run
(`AgentRun.MediaReferences`, in MongoDB, PostgreSQL and the in-memory store), so a run that is resumed after an approval or started
by another replica has it, and `AgentRunRequest.MediaReferences` carries it into the runtime.

For a native agent the runtime adds a short block that **the model reads** before the user message. It is stored as its own
hidden message, so the history and the run preview show only what the person wrote:

```
--- ATTACHED MEDIA ---
MediaId: 3f9c0d6a5e1b4c27a8d1e0b9c4f27a61
Kind: image
ContentType: image/png
Size: 482113 bytes
Dimensions: 1024x768
Expires: 2026-12-19T10:00:00Z
--- END OF MEDIA ---
```

The user message stores the attached media as `mediaParts` metadata, without bytes. Session history keeps image-only turns visible. History resolves media lifecycle state for the session owner when the media store is available. Media access also checks the caller and current retention state when the viewer opens an attachment.

### Images sent to the model

For a model that can view images, the block is followed by the bytes of each attached image (PNG, JPEG, GIF, WebP), in the same
message. The runtime reads them with the tenant and the user of the run through `IUserMediaContentReader`
(`Lari.AI.Core.UserMedia.Ports`, registered by `AddLariUserMedia`), so another user's item, an expired one and a deleted one are
never sent. Only the reference is stored with the conversation; the bytes are read again for each request.

Whether a model can view images comes from `Runtime:Context:Models:{key}:SupportsImages` when set, else from the
`image_input` capability of the provider's model list (Anthropic, Amazon Bedrock, Google Gemini and Vertex, OpenRouter, and the
OpenAI families known to read images). A model that cannot, or one nothing is known about, gets no bytes and a note telling it
that it cannot see the image and must say so.

| Key | Default | Rule |
| --- | --- | --- |
| `Runtime:Context:MaxImagesPerRequest` | 8 | Images sent in one request, newest first, earlier turns included; 0 sends none. An image left out is named to the model. |
| `Runtime:Context:MaxImageBytes` | 5 MiB | A larger image is not sent, and the model is told. |

Each image counts as about 1,600 tokens in the context estimate and is billed by the provider on every request that carries it.

An external CLI agent gets no block and no file: a request with `mediaIds` for one is refused with `400 media_not_supported`. The block is stored as a hidden `media_context` message and left out of the session history.

## A tool that needs the pixels

```csharp
public sealed class DescribeImageTool(IRunMediaReferences references, IUserMediaStore media)
{
    public async Task<byte[]?> ReadAsync(string tenantId, string userId, AgentRunId runId, string mediaId, CancellationToken ct)
    {
        // Only an id attached to this run is readable; the model cannot name another item of the user's.
        var reference = await references.FindAsync(tenantId, runId, mediaId, ct);
        if (reference is null) return null;
        var read = await media.OpenReadAsync(tenantId, userId, reference.MediaId, null, ct);
        // ... use read.Content ...
    }
}
```

`IRunMediaReferences` (`Lari.AI.Core.UserMedia.Ports`) has `ListAsync(tenantId, runId)` and `FindAsync(tenantId, runId, mediaId)`.
A delegated child run answers with the references of the run at the top of its delegation tree. Reading still goes through the
owner-and-expiry checks of `IUserMediaStore`.

## Configuration

| Key | Default | Rule |
| --- | --- | --- |
| `Lari:UserMedia:MaxImageBytes` | 10485760 (10 MB) | The largest image accepted, also the limit the chat shows. |
| `Lari:UserMedia:Enabled` | `auto` | `false` turns the store, and with it image upload, off. |

The rate limit `lari-media-upload` is fixed at 10 requests per minute per `tenantId:userId` and follows `Lari:RateLimiting:Enabled`
and `Lari:RateLimiting:Store` like the other policies.

## Limits

- The media is bound to the user and the tenant, not to a conversation: a `mediaId` of the same user can be attached to another
  conversation until it expires.
- Video, audio and other media stay references: the framework sends only images. A host tool reads the rest.
- The re-encode keeps the picture; colour profiles are not kept.
- There is no virus scan hook, and no thumbnail is stored: the chat shows the image from the media routes.

## Related documentation

- [API reference: user media](../api/index.md#user-media-apilarimedia)
- [User media store](../storage/user-media.md)
- [Long input as a file](long-chat-input.md)
- [Frontend guide](../frontend/index.md)
