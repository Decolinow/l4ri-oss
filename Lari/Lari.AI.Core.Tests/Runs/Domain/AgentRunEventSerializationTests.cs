using System.Text.Json;
using Lari.AI.Core.Runs.Domain;
using Xunit;

namespace Lari.AI.Core.Tests.Runs.Domain;

public sealed class AgentRunEventSerializationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FinishReasonAndError_RoundTrip(bool web)
    {
        var options = web ? JsonSerializerOptions.Web : JsonSerializerOptions.Default;
        var runEvent = new AgentRunEvent(AgentRunEventType.RunFailed, "failed", DateTimeOffset.UnixEpoch)
        {
            FinishReason = "length",
            Error = new AgentRunError("RateLimited", Retryable: true)
        };

        var restored = JsonSerializer.Deserialize<AgentRunEvent>(JsonSerializer.Serialize(runEvent, options), options)!;

        Assert.Equal("length", restored.FinishReason);
        Assert.Equal(runEvent.Error, restored.Error);
    }

    [Fact]
    public void AnEventWithoutThem_IsWrittenAsBeforeAndReadsBack()
    {
        var json = JsonSerializer.Serialize(new AgentRunEvent(AgentRunEventType.RunFailed, "failed", DateTimeOffset.UnixEpoch));

        Assert.DoesNotContain("FinishReason", json, StringComparison.Ordinal);
        Assert.DoesNotContain("\"Error\"", json, StringComparison.Ordinal);
        var restored = JsonSerializer.Deserialize<AgentRunEvent>(json)!;
        Assert.Null(restored.FinishReason);
        Assert.Null(restored.Error);
    }
}
