using Microsoft.Extensions.Configuration;
using Serilog;
using Xunit;

namespace Lari.AI.Observability.Logging.Tests;

public sealed class PhoneNumberRedactionTests
{
    [Fact]
    public void No_whole_number_reaches_the_sink()
    {
        var sink = new CapturingSink();
        var logger = LariLoggingExtensions.CreateLariLogger(
            new ConfigurationBuilder().Build(), "tests", sinks => sinks.WriteTo.Sink(sink));

        logger.Information("Message from {SenderId} to {RecipientId} on {PhoneNumberId}", "14155552671", "+551187654321", "106540352242922");

        var rendered = Assert.Single(sink.Events).RenderMessage();
        Assert.DoesNotContain("14155552671", rendered);
        Assert.DoesNotContain("551187654321", rendered);
        // Meta's id of the business number is not a personal number.
        Assert.Contains("106540352242922", rendered);
    }
}
