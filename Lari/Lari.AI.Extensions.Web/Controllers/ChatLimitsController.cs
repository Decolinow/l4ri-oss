using Lari.AI.Runtime.Conversations.LargeInput;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Lari.AI.Api.Controllers;

/// <summary>
/// The limits of one chat message, so the composer can show them before the first send (the create-run answer only reports the
/// inline limit after a message was sent). Read-only and the same for every signed-in user: it reports the host's
/// <c>Lari:Chat</c> options and nothing about the caller.
/// </summary>
[ApiController]
[Authorize]
[Route("api/lari/chat/limits")]
public sealed class ChatLimitsController(ChatInputOptions? options = null) : ControllerBase
{
    private readonly ChatInputOptions _options = options ?? new ChatInputOptions();

    /// <summary>
    /// <c>inlineInputCharacters</c>: a message longer than this is saved as a file and the model receives a preview.
    /// <c>maxInputCharacters</c>: the absolute limit, a message (or an inline attached text) longer than this is refused with
    /// <c>413</c> and the code <c>input_too_large</c>. <c>previewCharacters</c>: how much of a saved message the model still sees.
    /// </summary>
    [HttpGet]
    public IActionResult Get()
        => Ok(new
        {
            InlineInputCharacters = _options.InlineInputCharacters,
            MaxInputCharacters = _options.MaxInputCharacters,
            PreviewCharacters = _options.PreviewCharacters
        });
}
