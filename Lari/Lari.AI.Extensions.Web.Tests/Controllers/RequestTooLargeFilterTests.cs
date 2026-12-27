using Lari.AI.Api.Controllers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Controllers;

public sealed class RequestTooLargeFilterTests
{
    // A 27 MB upload got no answer: the declared length is judged before the body is read.
    [Theory]
    [InlineData(27L * 1024 * 1024, true)]
    [InlineData(1024L, false)]
    public void ADeclaredBodyOverTheLimit_IsAnswered413AtOnce(long length, bool refused)
    {
        var http = new DefaultHttpContext();
        http.Request.ContentLength = length;
        var action = new ActionDescriptor { EndpointMetadata = [new RequestSizeLimitAttribute(25 * 1024 * 1024)] };
        var context = new ResourceExecutingContext(new ActionContext(http, new RouteData(), action), [], []);

        new RequestTooLargeExceptionFilter().OnResourceExecuting(context);

        Assert.Equal(refused, context.Result is ObjectResult { StatusCode: StatusCodes.Status413PayloadTooLarge });
    }
}
