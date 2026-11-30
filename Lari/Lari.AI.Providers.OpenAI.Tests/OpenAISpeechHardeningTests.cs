using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Lari.AI.Core.Generation.Domain;
using Lari.AI.Providers.OpenAI.Configuration;
using Lari.AI.Providers.OpenAI.Exceptions;
using Lari.AI.Providers.OpenAI.Speech;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace Lari.AI.Providers.OpenAI.Tests;

/// <summary>Host-owned hosts and ceilings, the whole-call deadline, the Retry-After cap and the request id.</summary>
public sealed class OpenAISpeechHardeningTests
{
    private const string Key = "sk-test-secret-key";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class ScriptedHandler(Func<int, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(respond(++Calls));
    }

    private static HttpResponseMessage RateLimited(TimeSpan? retryAfter)
    {
        var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
        {
            Content = new StringContent("""{"error":{"message":"slow down","code":"rate_limit_exceeded"}}""", Encoding.UTF8, "application/json")
        };
        if (retryAfter is { } delay)
        {
            response.Headers.RetryAfter = new RetryConditionHeaderValue(delay);
        }

        return response;
    }

    private static HttpResponseMessage Audio(string? requestId = null)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) };
        response.Content.Headers.ContentType = new MediaTypeHeaderValue("audio/mpeg");
        if (requestId is not null)
        {
            response.Headers.TryAddWithoutValidation("x-request-id", requestId);
        }

        return response;
    }

    private static OpenAISpeechOptions Options(Action<OpenAISpeechOptions>? configure = null)
    {
        var options = new OpenAISpeechOptions { ApiKey = Key, BaseUrl = "https://api.example.test/v1", MaxRetries = 3, RetryBaseDelaySeconds = 0 };
        configure?.Invoke(options);
        return options;
    }

    private static Dictionary<string, string> Config(Action<Dictionary<string, string>>? configure = null)
    {
        var config = new Dictionary<string, string> { ["ApiKey"] = Key };
        configure?.Invoke(config);
        return config;
    }

    // ---- host-owned host list and ceilings -------------------------------------------------------------------

    [Fact]
    public void ATenantCannotWidenTheOperatorHostList()
    {
        var policy = new OpenAISpeechHostPolicy { AllowedBaseHosts = ["api.openai.com"] };

        Assert.Throws<ArgumentException>(() => OpenAISpeechSynthesisClientFactory.BuildOptions(
            Config(c => { c["BaseUrl"] = "https://tts.evil.example/v1"; c["AllowedBaseHosts"] = "evil.example"; }), policy));
        Assert.Throws<ArgumentException>(() => OpenAISpeechSynthesisClientFactory.BuildOptions(
            Config(c => { c["BaseUrl"] = "https://tts.example.test/v1"; c["AllowedBaseHosts"] = "api.openai.com, example.test"; }), policy));

        var narrowed = OpenAISpeechSynthesisClientFactory.BuildOptions(
            Config(c => { c["BaseUrl"] = "https://eu.api.openai.com/v1"; c["AllowedBaseHosts"] = "eu.api.openai.com"; }), policy);
        Assert.Equal(["eu.api.openai.com"], narrowed.AllowedBaseHosts);

        // Narrowing to a host outside the operator's list leaves nothing that the base URL can match.
        Assert.Throws<ArgumentException>(() => OpenAISpeechSynthesisClientFactory.BuildOptions(
            Config(c => { c["BaseUrl"] = "https://api.openai.com/v1"; c["AllowedBaseHosts"] = "other.example"; }), policy));
    }

    [Theory]
    [InlineData("https://127.0.0.1/v1")]
    [InlineData("https://[::1]/v1")]
    [InlineData("https://10.0.0.5/v1")]
    [InlineData("https://169.254.169.254/v1")]
    [InlineData("https://localhost/v1")]
    [InlineData("https://tts.localhost/v1")]
    public void LoopbackAndPrivateLiteralsAndLocalhostNames_AreRefusedUnlessTheOperatorListsThemExactly(string url)
    {
        var host = new Uri(url).IdnHost.Trim('[', ']');

        Assert.Throws<ArgumentException>(() => OpenAISpeechSynthesisClientFactory.BuildOptions(
            Config(c => c["BaseUrl"] = url), new OpenAISpeechHostPolicy()));
        Assert.Throws<ArgumentException>(() => OpenAISpeechSynthesisClientFactory.BuildOptions(
            Config(c => c["BaseUrl"] = url), new OpenAISpeechHostPolicy { AllowedBaseHosts = ["api.openai.com", "tts"] }));

        var listed = OpenAISpeechSynthesisClientFactory.BuildOptions(
            Config(c => c["BaseUrl"] = url), new OpenAISpeechHostPolicy { AllowedBaseHosts = [host] });
        Assert.Equal(url, listed.BaseUrl);
    }

    [Fact]
    public void ALocalhostSuffixEntryDoesNotCoverALiteral()
    {
        Assert.Throws<ArgumentException>(() => OpenAISpeechSynthesisClientFactory.BuildOptions(
            Config(c => c["BaseUrl"] = "https://10.1.2.3/v1"), new OpenAISpeechHostPolicy { AllowedBaseHosts = ["2.3", "1.2.3"] }));
    }

    [Fact]
    public void TenantLimits_AreClampedToTheHostCeilings()
    {
        var policy = new OpenAISpeechHostPolicy
        {
            MaxResponseBytes = 1000,
            MaxTimeoutSeconds = 30,
            MaxRetries = 1,
            MaxRetryBaseDelaySeconds = 4,
            MaxRetryAfterSeconds = 10
        };

        var options = OpenAISpeechSynthesisClientFactory.BuildOptions(Config(c =>
        {
            c["MaxResponseBytes"] = "99999999999";
            c["TimeoutSeconds"] = "99999";
            c["MaxRetries"] = "50";
            c["RetryBaseDelaySeconds"] = "9999";
        }), policy);

        Assert.Equal(1000, options.MaxResponseBytes);
        Assert.Equal(30, options.TimeoutSeconds);
        Assert.Equal(1, options.MaxRetries);
        Assert.Equal(4, options.RetryBaseDelaySeconds);
        Assert.Equal(10, options.MaxRetryAfterSeconds);

        var lower = OpenAISpeechSynthesisClientFactory.BuildOptions(Config(c => { c["MaxRetries"] = "0"; c["TimeoutSeconds"] = "5"; }), policy);
        Assert.Equal(0, lower.MaxRetries);
        Assert.Equal(5, lower.TimeoutSeconds);
    }

    [Fact]
    public void TheHostPolicy_IsReadFromHostConfiguration()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Lari:Providers:OpenAISpeech:AllowedBaseHosts"] = "api.openai.com, tts.example.test",
            ["Lari:Providers:OpenAISpeech:MaxResponseBytes"] = "1000",
            ["Lari:Providers:OpenAISpeech:MaxTimeoutSeconds"] = "45",
            ["Lari:Providers:OpenAISpeech:MaxRetries"] = "0",
            ["Lari:Providers:OpenAISpeech:MaxRetryBaseDelaySeconds"] = "3",
            ["Lari:Providers:OpenAISpeech:MaxRetryAfterSeconds"] = "20"
        }).Build());
        services.AddOpenAISpeech();
        using var provider = services.BuildServiceProvider();

        var policy = provider.GetRequiredService<IOptions<OpenAISpeechHostPolicy>>().Value;

        Assert.Equal(["api.openai.com", "tts.example.test"], policy.AllowedBaseHosts);
        Assert.Equal((1000L, 45, 0, 3, 20), (policy.MaxResponseBytes, policy.MaxTimeoutSeconds, policy.MaxRetries, policy.MaxRetryBaseDelaySeconds, policy.MaxRetryAfterSeconds));
    }

    // ---- redirects --------------------------------------------------------------------------------------------

    [Fact]
    public async Task ARedirectAnswer_IsAFailureAndTheKeyIsNeverSentToTheTarget()
    {
        var handler = new ScriptedHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.Redirect);
            response.Headers.Location = new Uri("https://evil.example/steal");
            return response;
        });
        var client = new OpenAISpeechSynthesisClient(Options(), new HttpClient(handler));

        var failure = await Assert.ThrowsAsync<OpenAISpeechException>(
            () => client.SynthesizeAsync(new SpeechSynthesisRequest("hi"), Ct));

        Assert.False(failure.IsRetryable);
        Assert.Equal(1, handler.Calls);
    }

    // ---- Retry-After and the call deadline --------------------------------------------------------------------

    [Fact]
    public async Task RetryAfter_IsCapped()
    {
        var waits = new List<TimeSpan>();
        var handler = new ScriptedHandler(call => call == 1 ? RateLimited(TimeSpan.FromHours(2)) : Audio());
        var client = new OpenAISpeechSynthesisClient(Options(o => { o.TimeoutSeconds = 600; o.MaxRetryAfterSeconds = 60; }), new HttpClient(handler))
        {
            Delay = (span, _) => { waits.Add(span); return Task.CompletedTask; }
        };

        var result = await client.SynthesizeAsync(new SpeechSynthesisRequest("hi"), Ct);

        Assert.Equal([TimeSpan.FromSeconds(60)], waits);
        Assert.NotNull(result);
    }

    [Fact]
    public async Task ARetryWaitBeyondTheCallDeadline_EndsTheCallWithoutWaiting()
    {
        var waits = new List<TimeSpan>();
        var handler = new ScriptedHandler(_ => RateLimited(TimeSpan.FromSeconds(50)));
        var client = new OpenAISpeechSynthesisClient(Options(o => { o.TimeoutSeconds = 10; o.MaxRetryAfterSeconds = 60; }), new HttpClient(handler))
        {
            Delay = (span, _) => { waits.Add(span); return Task.CompletedTask; }
        };

        var failure = await Assert.ThrowsAsync<OpenAISpeechException>(() => client.SynthesizeAsync(new SpeechSynthesisRequest("hi"), Ct));

        Assert.Equal(OpenAISpeechErrorCategory.RateLimited, failure.Category);
        Assert.Empty(waits);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task TheDeadlineCoversTheWholeCall_NotOnlyOneAttempt()
    {
        // The first answer is slow (about 0.6 s of a 1 s deadline); the retry then finds the deadline spent.
        var handler = new SlowThenSlowHandler();
        var client = new OpenAISpeechSynthesisClient(Options(o => { o.TimeoutSeconds = 1; o.MaxRetries = 3; }), new HttpClient(handler));

        var failure = await Assert.ThrowsAnyAsync<HttpRequestException>(() => client.SynthesizeAsync(new SpeechSynthesisRequest("hi"), Ct));

        Assert.IsType<OpenAISpeechException>(failure);
        Assert.True(handler.Calls <= 2);
    }

    private sealed class SlowThenSlowHandler : HttpMessageHandler
    {
        public int Calls;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            await Task.Delay(600, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("{}") };
        }
    }

    // ---- request id --------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("req_42", "req_42")]
    [InlineData("a1b2-c3.d4:e5", "a1b2-c3.d4:e5")]
    [InlineData("bad id with spaces", null)]
    [InlineData("<script>alert(1)</script>", null)]
    [InlineData("line\tbreak", null)]
    public async Task TheRequestId_IsKeptOnlyWhenItIsPlain(string value, string? expected)
    {
        var client = new OpenAISpeechSynthesisClient(Options(), new HttpClient(new ScriptedHandler(_ => Audio(value))));

        var result = await client.SynthesizeAsync(new SpeechSynthesisRequest("hi"), Ct);

        Assert.Equal(expected, result.ProviderRequestId);
    }

    [Fact]
    public async Task ATooLongRequestId_IsDropped()
    {
        var client = new OpenAISpeechSynthesisClient(Options(), new HttpClient(new ScriptedHandler(_ => Audio(new string('a', 500)))));

        var result = await client.SynthesizeAsync(new SpeechSynthesisRequest("hi"), Ct);

        Assert.Null(result.ProviderRequestId);
    }
}
