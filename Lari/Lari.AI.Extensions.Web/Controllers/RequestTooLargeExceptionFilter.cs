using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Lari.AI.Api.Controllers;

/// <summary>
/// Turns a body that is over the limit of <c>[RequestSizeLimit]</c> into a <c>413</c> with a message. The limit is enforced while the body is
/// bound, where the failure is a <see cref="BadHttpRequestException"/> that would otherwise reach the host's error handler as a <c>500</c>.
/// </summary>
public sealed class RequestTooLargeExceptionFilter : IExceptionFilter, IResourceFilter
{
    /// <summary>Refuses a request whose declared length is over the action's limit before any of it is read.</summary>
    public void OnResourceExecuting(ResourceExecutingContext context)
    {
        var limit = context.ActionDescriptor.EndpointMetadata.OfType<IRequestSizeLimitMetadata>().LastOrDefault()?.MaxRequestBodySize;
        if (context.HttpContext.Request.ContentLength > limit)
        {
            context.Result = TooLarge();
        }
    }

    /// <inheritdoc />
    public void OnResourceExecuted(ResourceExecutedContext context)
    {
    }

    private static ObjectResult TooLarge()
        => new(new { title = "File too large", message = "The request body is too large." })
        {
            StatusCode = StatusCodes.Status413PayloadTooLarge
        };

    /// <inheritdoc />
    /// <remarks>Only a <see cref="BadHttpRequestException"/> with status 413 is handled, answered as <c>413 { message }</c> and marked handled; any other exception passes through.</remarks>
    public void OnException(ExceptionContext context)
    {
        if (context.Exception is BadHttpRequestException { StatusCode: StatusCodes.Status413PayloadTooLarge })
        {
            context.Result = TooLarge();
            context.ExceptionHandled = true;
        }
    }
}
