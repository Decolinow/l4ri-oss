using Lari.AI.Runtime.Conversations.LargeInput;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Lari.AI.Api.Controllers;

/// <summary>The documented JSON answers of the long chat message feature that are not the plain <c>input_too_large</c> limit.</summary>
public static class LargeInputErrors
{
    /// <summary>The <c>code</c> of the <c>503</c> answer of <see cref="Unavailable"/>: <c>large_input_unavailable</c>.</summary>
    public const string UnavailableCode = "large_input_unavailable";

    /// <summary>A storage cap of <c>Lari:Chat</c> was reached: <c>413</c>, naming the cap, its limit and what is in use.</summary>
    public static IActionResult QuotaExceeded(LargeInputQuotaExceededException quota)
        => new ObjectResult(new
        {
            code = LargeInputQuotaExceededException.ErrorCode,
            message = quota.Message,
            cap = quota.Cap,
            limit = quota.Limit,
            used = quota.Used
        })
        {
            StatusCode = StatusCodes.Status413PayloadTooLarge
        };

    /// <summary>The long message could not be saved: <c>503</c>, so the client may try again.</summary>
    public static IActionResult Unavailable()
        => new ObjectResult(new
        {
            code = UnavailableCode,
            message = "The long message could not be saved right now. Try again, or send a shorter message."
        })
        {
            StatusCode = StatusCodes.Status503ServiceUnavailable
        };
}
