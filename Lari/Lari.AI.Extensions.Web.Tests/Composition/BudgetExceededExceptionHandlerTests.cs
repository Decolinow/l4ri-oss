using System.Text.Json;
using Lari.AI.Api;
using Lari.AI.Core.Shared.Errors;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Composition;

public sealed class BudgetExceededExceptionHandlerTests
{
    private const string Message = "Per-embedding token limit exceeded. Limit: 150, Current: 1741. Scope: Tenant";

    [Fact]
    public void TheHandlerIsRegistered()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddLariWebApi();

        using var provider = services.BuildServiceProvider();

        Assert.Contains(provider.GetServices<IExceptionHandler>(), handler => handler is BudgetExceededExceptionHandler);
    }

    [Fact]
    public async Task ABudgetRefusal_Is402WithAFixedMessageAndNoStack()
    {
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();

        var handled = await new BudgetExceededExceptionHandler().TryHandleAsync(
            context,
            new LariException(LariErrorCategory.BudgetExceeded, Message),
            TestContext.Current.CancellationToken);

        Assert.True(handled);
        Assert.Equal(StatusCodes.Status402PaymentRequired, context.Response.StatusCode);
        context.Response.Body.Position = 0;
        using var document = await JsonDocument.ParseAsync(context.Response.Body, cancellationToken: TestContext.Current.CancellationToken);
        var root = document.RootElement;
        Assert.Equal(BudgetExceededExceptionHandler.SafeDetail, root.GetProperty("detail").GetString());
        Assert.DoesNotContain("1741", root.GetRawText());
        Assert.Equal("budget_exceeded", root.GetProperty("code").GetString());
        Assert.DoesNotContain("   at ", root.GetRawText());
    }

    [Fact]
    public async Task AProviderCreditRefusal_Is402WithItsOwnCodeAndNoProviderText()
    {
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();

        var handled = await new BudgetExceededExceptionHandler().TryHandleAsync(
            context,
            new LariException(LariErrorCategory.ProviderQuotaExceeded, "OpenRouter error (402): account 1741 is out of credits"),
            TestContext.Current.CancellationToken);

        Assert.True(handled);
        Assert.Equal(StatusCodes.Status402PaymentRequired, context.Response.StatusCode);
        context.Response.Body.Position = 0;
        using var document = await JsonDocument.ParseAsync(context.Response.Body, cancellationToken: TestContext.Current.CancellationToken);
        var root = document.RootElement;
        Assert.Equal("provider_credit_exhausted", root.GetProperty("code").GetString());
        Assert.Equal(BudgetExceededExceptionHandler.ProviderCreditDetail, root.GetProperty("detail").GetString());
        Assert.DoesNotContain("1741", root.GetRawText());
        Assert.DoesNotContain("OpenRouter", root.GetRawText());
    }

    [Fact]
    public async Task OtherErrors_AreNotHandled()
    {
        var handler = new BudgetExceededExceptionHandler();
        var ct = TestContext.Current.CancellationToken;

        Assert.False(await handler.TryHandleAsync(new DefaultHttpContext(), new InvalidOperationException("x"), ct));
        Assert.False(await handler.TryHandleAsync(new DefaultHttpContext(), new LariException(LariErrorCategory.ProviderError, "x"), ct));
    }
}
