using Lari.AI.Api;
using Lari.AI.Core.Identity.Ports;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Composition;

public sealed class AccessCacheUnavailableExceptionHandlerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AStrictCacheFailureAnswers503WithItsCode()
    {
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();

        var handled = await new AccessCacheUnavailableExceptionHandler().TryHandleAsync(context, new AccessCacheUnavailableException(), Ct);

        Assert.True(handled);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, context.Response.StatusCode);
        context.Response.Body.Position = 0;
        Assert.Contains("access_cache_unavailable", await new StreamReader(context.Response.Body).ReadToEndAsync(Ct));
    }

    [Fact]
    public async Task AnyOtherExceptionIsLeftToTheNextHandler()
    {
        var handled = await new AccessCacheUnavailableExceptionHandler().TryHandleAsync(new DefaultHttpContext(), new InvalidOperationException(), Ct);

        Assert.False(handled);
    }
}
