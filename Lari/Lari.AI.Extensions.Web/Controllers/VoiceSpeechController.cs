using Lari.AI.Api.Security;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Voice.Domain;
using Lari.AI.Core.Voice.Ports;
using Lari.AI.Extensions.Web;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Security.Claims;
using System.Text.Json;

namespace Lari.AI.Api.Controllers;

/// <summary>A text to read aloud. Voice, language and speed left out keep the caller's preferences.</summary>
/// <param name="Text">The final reply text.</param>
/// <param name="VoiceId">The voice.</param>
/// <param name="Language">The language, as a BCP 47 tag.</param>
/// <param name="Speed">The speaking rate.</param>
/// <param name="SessionId">The chat session of the reply.</param>
public sealed record VoiceSpeechRequest(string? Text, string? VoiceId = null, string? Language = null, double? Speed = null, string? SessionId = null);

/// <summary>Reads a reply aloud for the signed-in user.</summary>
[ApiController]
[Authorize]
[RequireTenantClaim]
[Route("api/lari/voice/speech")]
public class VoiceSpeechController : ControllerBase
{
    /// <summary>The largest text a request may carry; how much of it is spoken is the tenant's limit.</summary>
    public const int MaxTextCharacters = 100_000;

    /// <summary>The media type of the response: one JSON object per line.</summary>
    public const string ContentType = "application/x-ndjson";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly IVoiceReplyService? _replies;

    /// <summary>Creates the controller.</summary>
    /// <param name="replies">The spoken reply service; without one the route answers 404.</param>
    public VoiceSpeechController(IVoiceReplyService? replies = null)
    {
        _replies = replies;
    }

    /// <summary>
    /// <c>POST api/lari/voice/speech</c>. Answers one line per sentence, as soon as its audio is ready:
    /// <c>{ index, text, audio (base64), contentType, engine, processedLocally, isLast, restNotRead }</c>. To stop the speech,
    /// abort the request. A refusal before the first sentence answers 429 (no voice minutes), 503 (engine unavailable) or 422
    /// with <c>{ code, message, limit, actual }</c>; after it, that object is the last line. 204 when there is nothing to say.
    /// </summary>
    /// <param name="request">The text and how to say it.</param>
    [HttpPost]
    public async Task<IActionResult> Speak([FromBody] VoiceSpeechRequest request)
    {
        if (_replies is null)
            return NotFound();
        if (string.IsNullOrWhiteSpace(request.Text) || request.Text.Length > MaxTextCharacters)
            return BadRequest(new { message = $"Text is required and takes at most {MaxTextCharacters} characters." });
        if (request.Speed is { } speed && !(speed >= VoicePreferences.MinSpeed && speed <= VoicePreferences.MaxSpeed))
            return BadRequest(new { message = "The speed is out of range." });

        var cancellationToken = HttpContext.RequestAborted;
        var reply = new VoiceReplyRequest(
            User.FindFirstValue(LariClaimTypes.TenantId) ?? "default",
            User.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty,
            request.Text)
        {
            VoiceId = request.VoiceId,
            Language = request.Language,
            Speed = request.Speed,
            SessionId = request.SessionId
        };

        var segments = _replies.SynthesizeAsync(reply, cancellationToken).GetAsyncEnumerator(cancellationToken);
        try
        {
            try
            {
                if (!await segments.MoveNextAsync())
                    return NoContent();
            }
            catch (VoiceRefusedException refusal)
            {
                var status = refusal.Reason switch
                {
                    VoiceRefusalReason.DailyMinutesExhausted => StatusCodes.Status429TooManyRequests,
                    VoiceRefusalReason.EngineUnavailable => StatusCodes.Status503ServiceUnavailable,
                    _ => StatusCodes.Status422UnprocessableEntity
                };
                return StatusCode(status, Refusal(refusal));
            }

            Response.ContentType = ContentType;
            Response.Headers.CacheControl = "no-store";
            try
            {
                do
                {
                    await WriteLineAsync(segments.Current, cancellationToken);
                }
                while (await segments.MoveNextAsync());
            }
            catch (VoiceRefusedException refusal)
            {
                await WriteLineAsync(Refusal(refusal), cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // The listener stopped the speech.
            }

            return new EmptyResult();
        }
        finally
        {
            await segments.DisposeAsync();
        }
    }

    private static object Refusal(VoiceRefusedException refusal)
        => new { code = refusal.Reason.ToString(), message = refusal.Message, limit = refusal.Limit, actual = refusal.Actual };

    private async Task WriteLineAsync<T>(T value, CancellationToken cancellationToken)
    {
        await JsonSerializer.SerializeAsync(Response.Body, value, Json, cancellationToken);
        await Response.Body.WriteAsync("\n"u8.ToArray(), cancellationToken);
        await Response.Body.FlushAsync(cancellationToken);
    }
}
