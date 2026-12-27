using Lari.AI.Runtime.Security;
using Lari.AI.Runtime.Tools.BuiltIn;
using Moq;
using Moq.Protected;
using System.Net;
using Xunit;

namespace Lari.AI.Runtime.Tests.Tools.Domain;

public class NetworkToolsTests
{
    private sealed class ScriptedHandler(Func<Uri, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<Uri> Requested { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requested.Add(request.RequestUri!);
            return Task.FromResult(respond(request.RequestUri!));
        }
    }

    private static HttpResponseMessage Redirect(HttpStatusCode status, string location)
    {
        var response = new HttpResponseMessage(status);
        response.Headers.TryAddWithoutValidation("Location", location);
        return response;
    }

    private static HttpResponseMessage Ok(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };

    [Fact]
    public void TheModelSuppliedClientNamesItself()
    {
        using var clients = new OutboundHttpClients();

        Assert.NotEmpty(clients.ModelSupplied.DefaultRequestHeaders.UserAgent);
    }

    [Fact]
    public async Task FollowsARedirectToAPublicUrl()
    {
        var handler = new ScriptedHandler(uri => uri.Host == "old.example.com"
            ? Redirect(HttpStatusCode.Found, "https://new.example.com/page")
            : Ok("final body"));
        var tools = new NetworkTools(OutboundHttpClients.FromUnguarded(new HttpClient(handler)));

        var result = await tools.FetchUrlContentAsync("http://old.example.com/", cancellationToken: TestContext.Current.CancellationToken).Text();

        Assert.Equal("final body", result);
        Assert.Equal(2, handler.Requested.Count);
    }

    [Fact]
    public async Task RelativeLocation_IsResolved()
    {
        var handler = new ScriptedHandler(uri => uri.AbsolutePath == "/a"
            ? Redirect(HttpStatusCode.MovedPermanently, "/b?x=1")
            : Ok("at b"));
        var tools = new NetworkTools(OutboundHttpClients.FromUnguarded(new HttpClient(handler)));

        var result = await tools.FetchUrlContentAsync("https://example.com/a", cancellationToken: TestContext.Current.CancellationToken).Text();

        Assert.Equal("at b", result);
        Assert.Equal("https://example.com/b?x=1", handler.Requested[1].AbsoluteUri);
    }

    [Theory]
    [InlineData("application/pdf")]
    [InlineData("image/png")]
    [InlineData("application/zip")]
    public async Task ANonTextualContentTypeIsRefusedWithTheTypeThatArrived(string mediaType)
    {
        var handler = new ScriptedHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent([0x25, 0x50, 0x44, 0x46, 0x2D, 0x31, 0x2E, 0x37]) { Headers = { ContentType = new(mediaType) } }
        });
        var tools = new NetworkTools(OutboundHttpClients.FromUnguarded(new HttpClient(handler)));

        var result = await tools.FetchUrlContentAsync("https://example.com/file", cancellationToken: TestContext.Current.CancellationToken).Text();

        Assert.Contains(mediaType, result, StringComparison.Ordinal);
        Assert.Contains("not text", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BinaryContentServedAsOctetStreamIsRefused()
    {
        var handler = new ScriptedHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent([0x50, 0x4B, 0x03, 0x04, 0x00, 0x00, 0x08, 0x00]) { Headers = { ContentType = new("application/octet-stream") } }
        });
        var tools = new NetworkTools(OutboundHttpClients.FromUnguarded(new HttpClient(handler)));

        var result = await tools.FetchUrlContentAsync("https://example.com/file.zip", cancellationToken: TestContext.Current.CancellationToken).Text();

        Assert.Contains("binary content", result, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("application/json")]
    [InlineData("application/vnd.api+json")]
    [InlineData("text/plain")]
    [InlineData("application/rss+xml")]
    public async Task TextualTypesAreStillRead(string mediaType)
    {
        var handler = new ScriptedHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"a\":1}", System.Text.Encoding.UTF8, mediaType)
        });
        var tools = new NetworkTools(OutboundHttpClients.FromUnguarded(new HttpClient(handler)));

        var result = await tools.FetchUrlContentAsync("https://example.com/data", cancellationToken: TestContext.Current.CancellationToken).Text();

        Assert.Equal("{\"a\":1}", result);
    }

    [Fact]
    public async Task StopsAfterFiveRedirects()
    {
        var handler = new ScriptedHandler(uri => Redirect(HttpStatusCode.Found, uri.AbsoluteUri + "x"));
        var tools = new NetworkTools(OutboundHttpClients.FromUnguarded(new HttpClient(handler)));

        var result = await tools.FetchUrlContentAsync("https://example.com/", cancellationToken: TestContext.Current.CancellationToken).Text();

        Assert.Contains("could not be fetched", result, StringComparison.Ordinal);
        Assert.Equal(6, handler.Requested.Count);
    }

    [Theory]
    [InlineData("file:///etc/passwd")]
    [InlineData("ftp://example.com/x")]
    public async Task RedirectToANonHttpScheme_IsRefused(string location)
    {
        var handler = new ScriptedHandler(_ => Redirect(HttpStatusCode.Found, location));
        var tools = new NetworkTools(OutboundHttpClients.FromUnguarded(new HttpClient(handler)));

        var result = await tools.FetchUrlContentAsync("https://example.com/", cancellationToken: TestContext.Current.CancellationToken).Text();

        Assert.Contains("could not be fetched", result, StringComparison.Ordinal);
        Assert.Single(handler.Requested);
    }

    [Fact]
    public async Task RedirectFromHttpsToHttp_IsRefused()
    {
        var handler = new ScriptedHandler(_ => Redirect(HttpStatusCode.Found, "http://example.com/plain"));
        var tools = new NetworkTools(OutboundHttpClients.FromUnguarded(new HttpClient(handler)));

        var result = await tools.FetchUrlContentAsync("https://example.com/", cancellationToken: TestContext.Current.CancellationToken).Text();

        Assert.Contains("could not be fetched", result, StringComparison.Ordinal);
        Assert.Single(handler.Requested);
    }

    [Fact]
    public async Task FetchUrlContentAsync_ReturnsContentOnSuccess()
    {
        // Arrange
        var handlerMock = new Mock<HttpMessageHandler>();
        var response = new HttpResponseMessage
        {
            StatusCode = HttpStatusCode.OK,
            Content = new StringContent("Hello from the web!"),
        };

        handlerMock
           .Protected()
           .Setup<Task<HttpResponseMessage>>(
              "SendAsync",
              ItExpr.IsAny<HttpRequestMessage>(),
              ItExpr.IsAny<CancellationToken>()
           )
           .ReturnsAsync(response);

        var httpClient = new HttpClient(handlerMock.Object);
        var tools = new NetworkTools(OutboundHttpClients.FromUnguarded(httpClient));

        // Act
        var result = await tools.FetchUrlContentAsync("https://example.com", cancellationToken: TestContext.Current.CancellationToken).Text();

        // Assert
        Assert.Equal("Hello from the web!", result);
    }

    [Fact]
    public async Task FetchUrlContentAsync_ReturnsErrorMessageOnFailure()
    {
        // Arrange
        var handlerMock = new Mock<HttpMessageHandler>();
        handlerMock
           .Protected()
           .Setup<Task<HttpResponseMessage>>(
              "SendAsync",
              ItExpr.IsAny<HttpRequestMessage>(),
              ItExpr.IsAny<CancellationToken>()
           )
           .ThrowsAsync(new HttpRequestException("DNS failure"));

        var httpClient = new HttpClient(handlerMock.Object);
        var tools = new NetworkTools(OutboundHttpClients.FromUnguarded(httpClient));

        // Act
        var result = await tools.FetchUrlContentAsync("https://invalid-url.com", cancellationToken: TestContext.Current.CancellationToken).Text();

        // Assert
        Assert.Contains("Network error", result);
        Assert.DoesNotContain("DNS failure", result);
    }

    [Fact]
    public async Task FetchUrlContentAsync_TruncatesOversizedBody()
    {
        // Arrange: body is larger than the 1 MiB read limit.
        string oversized = new string('A', 1024 * 1024 + 4096);
        var handlerMock = new Mock<HttpMessageHandler>();
        handlerMock
           .Protected()
           .Setup<Task<HttpResponseMessage>>(
              "SendAsync",
              ItExpr.IsAny<HttpRequestMessage>(),
              ItExpr.IsAny<CancellationToken>()
           )
           .ReturnsAsync(new HttpResponseMessage
           {
               StatusCode = HttpStatusCode.OK,
               Content = new StringContent(oversized),
           });

        var tools = new NetworkTools(OutboundHttpClients.FromUnguarded(new HttpClient(handlerMock.Object)));

        // Act
        var result = await tools.FetchUrlContentAsync("https://huge.example.com", cancellationToken: TestContext.Current.CancellationToken).Text();

        // Assert: the body is bounded and the truncation is explicit.
        Assert.Contains("[Content truncated", result);
        Assert.True(result.Length < 1024 * 1024 + 512, $"Result length {result.Length} exceeds the bound.");
    }

    [Fact]
    public async Task FetchUrlContentAsync_StopsReadingSoonAfterTheLimit()
    {
        var stream = new CountingStream(50L * 1024 * 1024);
        var tools = new NetworkTools(OutboundHttpClients.FromUnguarded(new HttpClient(HandlerReturning(new StreamContent(stream)))));

        var result = await tools.FetchUrlContentAsync("https://huge.example.com", cancellationToken: TestContext.Current.CancellationToken).Text();

        Assert.EndsWith("so only the first 1 MiB is shown.]", result, StringComparison.Ordinal);
        Assert.True(
            stream.BytesRead <= NetworkTools.MaxResponseBytes + 81_920,
            $"Read {stream.BytesRead} bytes before stopping.");
    }

    [Fact]
    public async Task FetchUrlContentAsync_ReturnsQuicklyWhenCancelled()
    {
        var tools = new NetworkTools(OutboundHttpClients.FromUnguarded(new HttpClient(HandlerReturning(new StreamContent(new HangingStream())))));
        using var cts = new CancellationTokenSource();
        cts.CancelAfter(TimeSpan.FromMilliseconds(100));

        var started = DateTime.UtcNow;
        // A cancel is surfaced as cancellation, not reported to the model as a fetch error.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => tools.FetchUrlContentAsync("https://slow.example.com", cancellationToken: cts.Token));

        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(1));
    }

    private const string SamplePage = """
        <!DOCTYPE html><html><head><title>Sample &amp; Page</title><style>p { color: red }</style>
        <script>var secret = "SCRIPT-BODY";</script></head>
        <body><nav><a href="/home">Home</a></nav><h1>Heading</h1><p>First   paragraph with <b>bold</b> text.</p>
        <!-- hidden comment --><p>Read <a href="https://example.com/more">the details</a>.</p>
        <noscript>NOSCRIPT-BODY</noscript></body></html>
        """;

    private static HttpResponseMessage Html(string body) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(body, System.Text.Encoding.UTF8, "text/html"),
    };

    [Fact]
    public async Task HtmlPage_IsReturnedAsReadableTextWithoutScripts()
    {
        var tools = new NetworkTools(OutboundHttpClients.FromUnguarded(new HttpClient(new ScriptedHandler(_ => Html(SamplePage)))));

        var result = await tools.FetchUrlContentAsync("https://example.com/", cancellationToken: TestContext.Current.CancellationToken).Text();

        Assert.StartsWith("Title: Sample & Page", result, StringComparison.Ordinal);
        Assert.Contains("First paragraph with bold text.", result);
        Assert.Contains("the details (https://example.com/more)", result);
        Assert.Contains("Home (/home)", result);
        Assert.DoesNotContain("<", result);
        Assert.DoesNotContain("SCRIPT-BODY", result);
        Assert.DoesNotContain("NOSCRIPT-BODY", result);
        Assert.DoesNotContain("color: red", result);
        Assert.DoesNotContain("hidden comment", result);
    }

    [Fact]
    public async Task HtmlPage_WithRawSet_IsReturnedAsTheSource()
    {
        var tools = new NetworkTools(OutboundHttpClients.FromUnguarded(new HttpClient(new ScriptedHandler(_ => Html(SamplePage)))));

        var result = await tools.FetchUrlContentAsync("https://example.com/", raw: true, cancellationToken: TestContext.Current.CancellationToken).Text();

        Assert.Equal(SamplePage, result);
    }

    [Fact]
    public async Task JsonBody_IsNotTouched()
    {
        const string json = "{\"a\": \"<b>x</b>\"}";
        var handler = new ScriptedHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json"),
        });
        var tools = new NetworkTools(OutboundHttpClients.FromUnguarded(new HttpClient(handler)));

        var result = await tools.FetchUrlContentAsync("https://example.com/", cancellationToken: TestContext.Current.CancellationToken).Text();

        Assert.Equal(json, result);
    }

    private static HttpMessageHandler HandlerReturning(HttpContent content)
    {
        var handlerMock = new Mock<HttpMessageHandler>();
        handlerMock
           .Protected()
           .Setup<Task<HttpResponseMessage>>(
              "SendAsync",
              ItExpr.IsAny<HttpRequestMessage>(),
              ItExpr.IsAny<CancellationToken>()
           )
           .ReturnsAsync(() => new HttpResponseMessage { StatusCode = HttpStatusCode.OK, Content = content });
        return handlerMock.Object;
    }

    /// <summary>A read-only stream that serves a fixed number of 'a' bytes and counts what was read.</summary>
    private sealed class CountingStream(long length) : Stream
    {
        public long BytesRead { get; private set; }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position { get => BytesRead; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => Fill(buffer.AsSpan(offset, count));

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(Fill(buffer.Span));

        private int Fill(Span<byte> target)
        {
            var count = (int)Math.Min(target.Length, length - BytesRead);
            target[..count].Fill((byte)'a');
            BytesRead += count;
            return count;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>A stream whose read never completes unless it is cancelled.</summary>
    private sealed class HangingStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task FetchUrlContentAsync_DoesNotLeakStatusOrExceptionDetailToModel()
    {
        // Arrange
        var handlerMock = new Mock<HttpMessageHandler>();
        handlerMock
           .Protected()
           .Setup<Task<HttpResponseMessage>>(
              "SendAsync",
              ItExpr.IsAny<HttpRequestMessage>(),
              ItExpr.IsAny<CancellationToken>()
           )
           .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.InternalServerError));

        var tools = new NetworkTools(OutboundHttpClients.FromUnguarded(new HttpClient(handlerMock.Object)));

        // Act
        var result = await tools.FetchUrlContentAsync("https://broken.example.com", cancellationToken: TestContext.Current.CancellationToken).Text();

        // Assert
        Assert.StartsWith("Network error", result);
        Assert.DoesNotContain("500", result);
        Assert.DoesNotContain("InternalServerError", result);
    }

    [Fact]
    public async Task FetchUrlContentAsync_ReturnsLargeContentForRuntimeMaterialization()
    {
        // Arrange
        string largeContent = new string('A', 15000);
        var handlerMock = new Mock<HttpMessageHandler>();
        var response = new HttpResponseMessage
        {
            StatusCode = HttpStatusCode.OK,
            Content = new StringContent(largeContent),
        };

        handlerMock
           .Protected()
           .Setup<Task<HttpResponseMessage>>(
              "SendAsync",
              ItExpr.IsAny<HttpRequestMessage>(),
              ItExpr.IsAny<CancellationToken>()
           )
           .ReturnsAsync(response);

        var httpClient = new HttpClient(handlerMock.Object);
        var tools = new NetworkTools(OutboundHttpClients.FromUnguarded(httpClient));

        // Act
        var result = await tools.FetchUrlContentAsync("https://large.com", cancellationToken: TestContext.Current.CancellationToken).Text();

        // Assert
        Assert.Equal(15_000, result.Length);
        Assert.DoesNotContain("[Content truncated", result);
    }
}
