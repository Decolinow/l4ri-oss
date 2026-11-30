using Lari.AI.Api.Controllers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Controllers;

/// <summary>A body over a <c>[RequestSizeLimit]</c> answers 413, not a 500 from the error handler.</summary>
public sealed class RequestTooLargeExceptionFilterTests
{
    private static ExceptionContext Context(Exception exception)
        => new(new ActionContext(new DefaultHttpContext(), new RouteData(), new ActionDescriptor()), [])
        {
            Exception = exception
        };

    [Fact]
    public void AnOversizedBody_Answers413AndIsHandled()
    {
        var context = Context(new BadHttpRequestException("too big", StatusCodes.Status413PayloadTooLarge));

        new RequestTooLargeExceptionFilter().OnException(context);

        Assert.True(context.ExceptionHandled);
        Assert.Equal(StatusCodes.Status413PayloadTooLarge, Assert.IsType<ObjectResult>(context.Result).StatusCode);
    }

    [Fact]
    public void AnyOtherException_IsLeftAlone()
    {
        var context = Context(new BadHttpRequestException("bad", StatusCodes.Status400BadRequest));

        new RequestTooLargeExceptionFilter().OnException(context);

        Assert.False(context.ExceptionHandled);
        Assert.Null(context.Result);
    }
}
