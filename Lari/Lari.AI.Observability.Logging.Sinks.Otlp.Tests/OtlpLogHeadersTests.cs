using Serilog;
using Xunit;

namespace Lari.AI.Observability.Logging.Sinks.Otlp.Tests;

public class OtlpLogHeadersTests
{
    private static Serilog.Core.Logger CreateLogger(FakeOtlpReceiver receiver, IDictionary<string, string> headers) =>
        new LoggerConfiguration()
            .AddOtlpLogSink(new OtlpLogSinkOptions
            {
                Endpoint = new Uri("http://collector.test:4318"),
                Protocol = OtlpLogSinkOptions.ProtocolHttpProtobuf,
                HttpMessageHandler = receiver,
                Headers = headers,
                BufferingTimeLimit = TimeSpan.FromMilliseconds(20),
            })
            .CreateLogger();

    [Fact]
    public void CollectorRequiringAHeader_ReceivesTheLogs_WhenTheHeaderIsConfigured()
    {
        var receiver = new FakeOtlpReceiver { RequiredHeader = ("authorization", "Bearer s3cret") };
        var headers = OtlpHeaderParser.Parse("authorization=Bearer%20s3cret,x-scope-orgid=tenant-1").ToDictionary(p => p.Key, p => p.Value);
        var logger = CreateLogger(receiver, headers);

        logger.Information("header-test-event");
        logger.Dispose();

        Assert.NotEmpty(receiver.Requests);
        Assert.Equal(0, receiver.Rejected);
        Assert.All(receiver.RequestHeaders, h =>
        {
            Assert.Equal("Bearer s3cret", h["authorization"]);
            Assert.Equal("tenant-1", h["x-scope-orgid"]);
        });
        Assert.True(Bytes.Contains(receiver.Requests, "header-test-event"));
    }

    [Fact]
    public void MissingHeader_IsRejectedByTheCollector_AndTheSinkDoesNotThrow()
    {
        var receiver = new FakeOtlpReceiver { RequiredHeader = ("authorization", "Bearer s3cret") };
        var logger = CreateLogger(receiver, new Dictionary<string, string>());

        var thrown = Record.Exception(() =>
        {
            logger.Information("rejected-event");
            logger.Dispose();
        });

        Assert.Null(thrown);
        Assert.True(receiver.Rejected > 0, "the collector saw the export and refused it");
    }
}
