using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Lari.AI.Api.Controllers;

/// <summary>
/// Turns a body that is over the limit of <c>[RequestSizeLimit]</c> into a <c>413</c> with a message. The limit is enforced while the body is
/// bound, where the failure is a <see cref="BadHttpRequestException"/> that would otherwise reach the host's error handler as a <c>500</c>.
/// </summary>
public sealed class RequestTooLargeExceptionFilter : IExceptionFilter
{
    /// <inheritdoc />
    /// <remarks>Only a <see cref="BadHttpRequestException"/> with status 413 is handled, answered as <c>413 { message }</c> and marked handled; any other exception passes through.</remarks>
    public void OnException(ExceptionContext context)
    {
        if (context.Exception is BadHttpRequestException { StatusCode: StatusCodes.Status413PayloadTooLarge })
        {
            context.Result = new ObjectResult(new { message = "The request body is too large." })
            {
                StatusCode = StatusCodes.Status413PayloadTooLarge
            };
            context.ExceptionHandled = true;
        }
    }
}
