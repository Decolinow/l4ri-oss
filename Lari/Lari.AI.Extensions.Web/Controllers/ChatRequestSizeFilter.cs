using Lari.AI.Runtime.Conversations.LargeInput;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Lari.AI.Api.Controllers;

/// <summary>
/// Gives the run-creation endpoint a request body limit that fits <c>Lari:Chat:MaxInputCharacters</c> (Kestrel's default of
/// 30 MiB would otherwise decide) and turns a body that exceeds it into the same documented <c>413</c> answer as a message that is
/// too long once it has been read. The limit is set before the body is bound, because binding is where an oversized body fails.
/// </summary>
public sealed class ChatRequestSizeFilter(ChatInputOptions? options = null) : IResourceFilter, IExceptionFilter
{
    private readonly ChatInputOptions _options = options ?? new ChatInputOptions();

    /// <summary>Stable <c>code</c> of the <c>413</c> answer (<c>input_too_large</c>).</summary>
    public const string ErrorCode = "input_too_large";

    /// <inheritdoc />
    /// <remarks>Raises the per-request body limit to <c>ChatInputOptions.MaxRequestBodyBytes</c> when the server feature allows it (it is skipped when the feature is missing or read-only).</remarks>
    public void OnResourceExecuting(ResourceExecutingContext context)
    {
        var feature = context.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (feature is { IsReadOnly: false })
        {
            feature.MaxRequestBodySize = _options.MaxRequestBodyBytes;
        }
    }

    /// <inheritdoc />
    /// <remarks>Does nothing.</remarks>
    public void OnResourceExecuted(ResourceExecutedContext context)
    {
    }

    /// <inheritdoc />
    /// <remarks>Only a <see cref="BadHttpRequestException"/> with status 413 is handled: it becomes the <see cref="TooLarge"/> answer (no character count) and the exception is marked handled. Other exceptions pass through.</remarks>
    public void OnException(ExceptionContext context)
    {
        if (context.Exception is BadHttpRequestException { StatusCode: StatusCodes.Status413PayloadTooLarge })
        {
            context.Result = TooLarge(null, _options.MaxInputCharacters, "The request");
            context.ExceptionHandled = true;
        }
    }

    /// <summary>The first text of the request that is longer than <paramref name="maxCharacters"/>, or null when all fit.</summary>
    public static (long Characters, string What)? FindOversize(CreateRunRequest request, int maxCharacters)
    {
        if (request.Input is { } input && input.Length > maxCharacters) return (input.Length, "The message");
        if (request.FileContents is not null)
        {
            foreach (var file in request.FileContents)
            {
                if (file.Content is { } content && content.Length > maxCharacters)
                {
                    return (content.Length, $"The attached text '{file.FileName}'");
                }
            }
        }

        return null;
    }

    /// <summary>The documented answer for a text over the absolute limit: <c>413</c> with a stable <c>code</c>.</summary>
    public static IActionResult TooLarge(long? characters, int maxCharacters, string what)
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        var size = characters is { } count ? $" ({count.ToString("N0", inv)} characters)" : string.Empty;
        return new ObjectResult(new
        {
            code = ErrorCode,
            message = $"{what} is too large{size}. The limit is {maxCharacters.ToString("N0", inv)} characters; send the text as a file attachment or split it.",
            maxCharacters
        })
        {
            StatusCode = StatusCodes.Status413PayloadTooLarge
        };
    }
}
