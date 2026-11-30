using Lari.AI.Core.Runs.Domain;
using Lari.AI.Data.Streaming;
using Microsoft.Extensions.Options;
using Xunit;

namespace Lari.AI.Data.Streaming.Tests;

public sealed class DefaultEventRouterTests
{
    [Fact]
    public async Task RouteEventAsync_SendsMatchingEventToConfiguredSink()
    {
        var sink = new RecordingSink("audit");
        var router = CreateRouter(sink, new SinkRouteOptions { SinkName = "audit" });
        var @event = CreateEvent(AgentRunEventType.RunStarted);

        await router.RouteEventAsync(@event, TestContext.Current.CancellationToken);

        Assert.Equal([@event], sink.Events);
    }

    [Fact]
    public async Task RouteEventAsync_SkipsEventExcludedByConfiguredTypes()
    {
        var sink = new RecordingSink("audit");
        var router = CreateRouter(sink, new SinkRouteOptions
        {
            SinkName = "audit",
            IncludedEventTypes = [AgentRunEventType.RunCompleted.ToString()]
        });

        await router.RouteEventAsync(CreateEvent(AgentRunEventType.RunStarted), TestContext.Current.CancellationToken);

        Assert.Empty(sink.Events);
    }

    [Fact]
    public async Task RouteEventAsync_WithTenantFilter_DeliversOnlyTheMatchingTenant()
    {
        var sink = new RecordingSink("audit");
        var router = CreateRouter(sink, Route(("TenantId", "tenant-a")));
        var matching = CreateEvent(AgentRunEventType.RunStarted) with { TenantId = "tenant-a" };
        var other = CreateEvent(AgentRunEventType.RunStarted) with { TenantId = "tenant-b" };

        await router.RouteEventAsync(matching, TestContext.Current.CancellationToken);
        await router.RouteEventAsync(other, TestContext.Current.CancellationToken);

        Assert.Equal([matching], sink.Events);
    }

    [Fact]
    public async Task RouteEventAsync_WithTwoFilters_RequiresBothToMatch()
    {
        var sink = new RecordingSink("audit");
        var router = CreateRouter(sink, Route(("TenantId", "tenant-a"), ("AgentName", "support")));
        var both = CreateEvent(AgentRunEventType.RunStarted) with { TenantId = "tenant-a", AgentName = "support" };
        var tenantOnly = CreateEvent(AgentRunEventType.RunStarted) with { TenantId = "tenant-a", AgentName = "reports" };
        var agentOnly = CreateEvent(AgentRunEventType.RunStarted) with { TenantId = "tenant-b", AgentName = "support" };

        foreach (var @event in new[] { tenantOnly, agentOnly, both })
        {
            await router.RouteEventAsync(@event, TestContext.Current.CancellationToken);
        }

        Assert.Equal([both], sink.Events);
    }

    [Fact]
    public async Task RouteEventAsync_FilterKeyIsCaseInsensitiveButTheValueIsNot()
    {
        var sink = new RecordingSink("audit");
        var keyRouter = CreateRouter(sink, Route(("tenantid", "tenant-a")));
        var valueSink = new RecordingSink("audit");
        var valueRouter = CreateRouter(valueSink, Route(("TenantId", "Tenant-A")));
        var @event = CreateEvent(AgentRunEventType.RunStarted) with { TenantId = "tenant-a" };

        await keyRouter.RouteEventAsync(@event, TestContext.Current.CancellationToken);
        await valueRouter.RouteEventAsync(@event, TestContext.Current.CancellationToken);

        Assert.Single(sink.Events);
        Assert.Empty(valueSink.Events);
    }

    [Fact]
    public async Task RouteEventAsync_WithACommaSeparatedValue_MatchesAnyListedEntry()
    {
        var sink = new RecordingSink("audit");
        var router = CreateRouter(sink, Route(("AgentName", "a,b")));
        var fromA = CreateEvent(AgentRunEventType.RunStarted) with { AgentName = "a" };
        var fromB = CreateEvent(AgentRunEventType.RunStarted) with { AgentName = "b" };
        var fromC = CreateEvent(AgentRunEventType.RunStarted) with { AgentName = "c" };

        foreach (var @event in new[] { fromA, fromB, fromC })
        {
            await router.RouteEventAsync(@event, TestContext.Current.CancellationToken);
        }

        Assert.Equal([fromA, fromB], sink.Events);
    }

    [Fact]
    public async Task RouteEventAsync_AnEventWithoutTheFilteredPropertyNeverMatches()
    {
        var sink = new RecordingSink("audit");
        var router = CreateRouter(sink, Route(("AgentName", "support")));

        await router.RouteEventAsync(CreateEvent(AgentRunEventType.RunStarted), TestContext.Current.CancellationToken);
        await router.RouteEventAsync(
            CreateEvent(AgentRunEventType.RunStarted) with { AgentName = string.Empty },
            TestContext.Current.CancellationToken);

        Assert.Empty(sink.Events);
    }

    [Fact]
    public async Task RouteEventAsync_FiltersCombineWithIncludedEventTypes()
    {
        var sink = new RecordingSink("audit");
        var route = Route(("TenantId", "tenant-a"));
        route.IncludedEventTypes = [AgentRunEventType.RunCompleted.ToString()];
        var router = CreateRouter(sink, route);
        var wrongType = CreateEvent(AgentRunEventType.RunStarted) with { TenantId = "tenant-a" };
        var wrongTenant = CreateEvent(AgentRunEventType.RunCompleted) with { TenantId = "tenant-b" };
        var both = CreateEvent(AgentRunEventType.RunCompleted) with { TenantId = "tenant-a" };

        foreach (var @event in new[] { wrongType, wrongTenant, both })
        {
            await router.RouteEventAsync(@event, TestContext.Current.CancellationToken);
        }

        Assert.Equal([both], sink.Events);
    }

    [Fact]
    public async Task RouteEventAsync_FiltersRunIdentifiersByTheirGuidText()
    {
        var runId = AgentRunId.Create();
        var parent = AgentRunId.Create();
        var matching = CreateEvent(AgentRunEventType.RunStarted) with { RunId = runId, ParentRunId = parent };
        var wrongParentSink = new RecordingSink("audit");
        var wrongParent = CreateRouter(
            wrongParentSink, Route(("RunId", runId.Value.ToString()), ("ParentRunId", Guid.NewGuid().ToString())));
        var rightSink = new RecordingSink("audit");
        var right = CreateRouter(
            rightSink, Route(("RunId", runId.Value.ToString()), ("ParentRunId", parent.Value.ToString())));

        await wrongParent.RouteEventAsync(matching, TestContext.Current.CancellationToken);
        await right.RouteEventAsync(matching, TestContext.Current.CancellationToken);

        Assert.Empty(wrongParentSink.Events);
        Assert.Single(rightSink.Events);
    }

    [Fact]
    public async Task RouteEventAsync_WithAnEmptyFilterSet_BehavesAsBefore()
    {
        var sink = new RecordingSink("audit");
        var router = CreateRouter(sink, new SinkRouteOptions { SinkName = "audit" });

        await router.RouteEventAsync(CreateEvent(AgentRunEventType.RunStarted), TestContext.Current.CancellationToken);

        Assert.Single(sink.Events);
    }

    [Fact]
    public async Task RouteEventAsync_AnUnsupportedFilterKeyNeverDeliversEvents()
    {
        // Host startup validation rejects the key; if validation is bypassed the route fails closed.
        var sink = new RecordingSink("audit");
        var router = CreateRouter(sink, Route(("Colour", "red")));

        await router.RouteEventAsync(CreateEvent(AgentRunEventType.RunStarted), TestContext.Current.CancellationToken);

        Assert.Empty(sink.Events);
    }

    private static SinkRouteOptions Route(params (string Key, string Value)[] filters) => new()
    {
        SinkName = "audit",
        MetadataFilters = filters.ToDictionary(filter => filter.Key, filter => filter.Value)
    };

    private static DefaultEventRouter CreateRouter(RecordingSink sink, SinkRouteOptions route) =>
        new([sink], Options.Create(new StreamingOptions { Routes = [route] }));

    private static AgentRunEvent CreateEvent(AgentRunEventType type) =>
        new(type, "test", DateTimeOffset.UnixEpoch);

    private sealed class RecordingSink(string name) : ILariEventSink
    {
        public string Name { get; } = name;
        public List<AgentRunEvent> Events { get; } = [];

        public ValueTask WriteAsync(AgentRunEvent @event, CancellationToken ct = default)
        {
            Events.Add(@event);
            return ValueTask.CompletedTask;
        }
    }
}
