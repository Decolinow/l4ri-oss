using System.Security.Claims;
using Lari.AI.Observability.Logging.Context;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Serilog;
using Xunit;

namespace Lari.AI.Observability.Logging.Tests;

public class ContextTests
{
    private sealed class FixedProvider(string? tenant) : ILogContextProvider
    {
        public string? GetTenantId() => tenant;
    }

    private sealed class ThrowingProvider : ILogContextProvider
    {
        public string? GetTenantId() => throw new InvalidOperationException("boom");
    }

    private static (Serilog.Core.Logger Logger, CapturingSink Sink) CreateLogger(ILogContextProvider? provider)
    {
        var sink = new CapturingSink();
        var logger = LariLoggingExtensions.CreateLariLogger(
            new ConfigurationBuilder().Build(),
            "tests",
            sinks => sinks.WriteTo.Sink(sink),
            enrichers => enrichers.Enrich.With(new TenantIdEnricher(provider)));
        return (logger, sink);
    }

    [Fact]
    public void TenantEnricher_AddsTheTenantWhenThereIsOne()
    {
        var (logger, sink) = CreateLogger(new FixedProvider("tenant-a"));

        logger.Information("hello");

        Assert.Equal("\"tenant-a\"", Assert.Single(sink.Events).Properties["tenant_id"].ToString());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void TenantEnricher_LeavesThePropertyOutWhenThereIsNoTenant(string? tenant)
    {
        var (logger, sink) = CreateLogger(new FixedProvider(tenant));

        logger.Information("hello");

        Assert.False(Assert.Single(sink.Events).Properties.ContainsKey("tenant_id"));
    }

    [Fact]
    public void TenantEnricher_IsNullSafeForAMissingOrThrowingProvider()
    {
        var (missing, missingSink) = CreateLogger(null);
        var (throwing, throwingSink) = CreateLogger(new ThrowingProvider());

        missing.Information("one");
        throwing.Information("two");

        Assert.False(Assert.Single(missingSink.Events).Properties.ContainsKey("tenant_id"));
        Assert.False(Assert.Single(throwingSink.Events).Properties.ContainsKey("tenant_id"));
    }

    [Fact]
    public void TenantEnricher_DoesNotOverrideAnExplicitProperty()
    {
        var (logger, sink) = CreateLogger(new FixedProvider("from-provider"));

        logger.ForContext("tenant_id", "explicit").Information("hello");

        Assert.Equal("\"explicit\"", Assert.Single(sink.Events).Properties["tenant_id"].ToString());
    }

    [Fact]
    public void ClaimProvider_ReadsTheTenantClaimOfTheRequestPrincipal()
    {
        var context = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("lari:tenant_id", "tenant-b")], "test")),
        };
        var provider = new HttpContextLogContextProvider(new HttpContextAccessor { HttpContext = context });

        Assert.Equal("tenant-b", provider.GetTenantId());
    }

    [Fact]
    public void ClaimProvider_ReturnsNullWithoutARequestOrAClaim()
    {
        Assert.Null(new HttpContextLogContextProvider(new HttpContextAccessor { HttpContext = null }).GetTenantId());
        Assert.Null(new HttpContextLogContextProvider(new HttpContextAccessor { HttpContext = new DefaultHttpContext() }).GetTenantId());
    }

    [Fact]
    public async Task Correlation_ThePushedPropertyIsOnEveryEventDuringTheRequest()
    {
        var (logger, sink) = CreateLogger(null);
        var context = new DefaultHttpContext();
        context.Request.Headers[CorrelationIdMiddleware.HeaderName] = "req-123.abc";
        var middleware = new CorrelationIdMiddleware(_ =>
        {
            logger.Information("inside");
            return Task.CompletedTask;
        });

        await middleware.InvokeAsync(context);
        logger.Information("outside");

        Assert.Equal(2, sink.Events.Count);
        Assert.Equal("\"req-123.abc\"", sink.Events[0].Properties["correlation_id"].ToString());
        Assert.False(sink.Events[1].Properties.ContainsKey("correlation_id"));
        Assert.Equal("req-123.abc", context.Response.Headers[CorrelationIdMiddleware.HeaderName].ToString());
        Assert.Equal("req-123.abc", context.Items[CorrelationIdMiddleware.ItemKey]);
    }

    [Fact]
    public async Task Correlation_GeneratesAnIdWhenTheHeaderIsMissing()
    {
        var context = new DefaultHttpContext();

        await new CorrelationIdMiddleware(_ => Task.CompletedTask).InvokeAsync(context);

        var id = context.Response.Headers[CorrelationIdMiddleware.HeaderName].ToString();
        Assert.Equal(32, id.Length);
        Assert.True(Guid.TryParseExact(id, "N", out _));
    }

    [Theory]
    [InlineData("has space")]
    [InlineData("new\nline")]
    [InlineData("<script>")]
    [InlineData("maria@example.com")]
    public void Correlation_RefusesUnsafeHeaderValues(string candidate)
    {
        var id = CorrelationIdMiddleware.Resolve(candidate);

        Assert.NotEqual(candidate, id);
        Assert.Equal(32, id.Length);
    }

    [Fact]
    public void Correlation_RefusesTooLongValuesAndAcceptsTheLimit()
    {
        Assert.Equal(32, CorrelationIdMiddleware.Resolve(new string('a', CorrelationIdMiddleware.MaxLength + 1)).Length);
        var atLimit = new string('a', CorrelationIdMiddleware.MaxLength);
        Assert.Equal(atLimit, CorrelationIdMiddleware.Resolve(atLimit));
    }

    [Fact]
    public void Correlation_TwoGeneratedIdsDiffer()
    {
        Assert.NotEqual(CorrelationIdMiddleware.Resolve(null), CorrelationIdMiddleware.Resolve(null));
    }
}
