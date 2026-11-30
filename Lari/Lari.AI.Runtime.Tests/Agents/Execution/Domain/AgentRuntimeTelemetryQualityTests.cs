using System.Diagnostics;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Microsoft.Extensions.AI;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

/// <summary>Telemetry quality: duration histograms use second-scale buckets, and a failed run marks its span as an error.</summary>
public sealed class AgentRuntimeTelemetryQualityTests
{
    [Fact]
    public void DurationHistograms_CarryBucketAdviceInSeconds()
    {
        var runBuckets = LariDiagnostics.RunDurationHistogram.Advice?.HistogramBucketBoundaries;

        Assert.NotNull(runBuckets);
        // Sub-second runs must resolve into separate buckets; the default millisecond buckets start at 0, 5, 10.
        Assert.Contains(0.1, runBuckets);
        Assert.Contains(0.5, runBuckets);
        Assert.Contains(60.0, runBuckets);
        Assert.True(runBuckets.Zip(runBuckets.Skip(1), (a, b) => a < b).All(ordered => ordered), "bucket boundaries must increase");
        Assert.NotNull(LariDiagnostics.CliAttemptDurationHistogram.Advice?.HistogramBucketBoundaries);
        Assert.NotNull(LariDiagnostics.RagPreviewDurationHistogram.Advice?.HistogramBucketBoundaries);
    }

    [Fact]
    public async Task RunAsync_AFailedRun_MarksTheAgentRunSpanAsError()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var agentName = $"span-status-agent-{Guid.NewGuid():N}";
        var spans = new List<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == LariDiagnostics.ServiceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                if (activity.OperationName == "AgentRun" && activity.GetTagItem("lari.agent.name")?.ToString() == agentName)
                {
                    lock (spans) spans.Add(activity);
                }
            },
        };
        ActivitySource.AddActivityListener(listener);

        var registry = new InMemoryAgentRegistry();
        registry.Register(AgentDefinitions.CreateDefault(agentName, "Desc", "System Prompt"));
        var agent = (await registry.ListAsync("tenant-1", cancellationToken: cancellationToken)).Single(a => a.Name == agentName);
        var client = new Mock<IChatClient>();
        client
            .Setup(c => c.GetStreamingResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .Throws(new InvalidOperationException("provider unavailable"));
        client
            .Setup(c => c.GetService(It.Is<Type>(t => t == typeof(ChatClientMetadata)), It.IsAny<object?>()))
            .Returns(new ChatClientMetadata("mock-provider", new Uri("https://example.invalid"), "model-alpha"));
        var runtime = new InMemoryAgentRuntime(agentRegistry: registry, chatClientProvider: new DefaultChatClientProvider(client.Object));

        var events = await runtime
            .RunAsync(new AgentRunRequest(agent.Id, "Hello") { TenantId = "tenant-1", UserId = "user-1" }, cancellationToken: cancellationToken)
            .ToListAsync(cancellationToken: cancellationToken);

        Assert.Contains(events, e => e.Type == AgentRunEventType.RunFailed);
        var span = Assert.Single(spans);
        Assert.Equal(ActivityStatusCode.Error, span.Status);
        Assert.Null(span.StatusDescription);
    }
}
