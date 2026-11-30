using System.Net;
using System.Text;
using Lari.AI.Providers.Anthropic.Chat;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Lari.AI.Providers.Anthropic.Tests;

/// <summary>
/// The request fingerprint is the opt-in diagnostic for prompt-cache misses: hashes and lengths of the request parts, never content,
/// off unless <c>Lari:Diagnostics:AnthropicRequestFingerprints</c> is true.
/// </summary>
public sealed class AnthropicRequestFingerprintTests
{
    private const string Secret = "TOP-SECRET-PROMPT-TEXT-91823";

    [Fact]
    public async Task ItIsOffByDefault()
    {
        var loggers = new CapturingLoggerFactory();
        using var client = Create(loggers, configuration: null);

        await Ask(client, "Hello " + Secret);

        Assert.DoesNotContain(loggers.Lines, line => line.Contains("fingerprint", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task WhenTheConfigurationKeyIsTrue_EachRequestLogsHashesAndLengthsAndNoContent()
    {
        var loggers = new CapturingLoggerFactory();
        using var client = Create(loggers, new Dictionary<string, string?> { [AnthropicRequestFingerprint.ConfigurationKey] = "true" });

        await client.GetResponseAsync(
            [new ChatMessage(ChatRole.System, "System " + Secret), new ChatMessage(ChatRole.User, "Hello " + Secret)],
            new ChatOptions { Tools = [AIFunctionFactory.Create(() => Secret, "a_tool", "Describes " + Secret)] },
            TestContext.Current.CancellationToken);

        var line = Assert.Single(loggers.Lines, line => line.Contains("fingerprint", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(Secret, line, StringComparison.Ordinal);
        Assert.DoesNotContain("a_tool", line, StringComparison.Ordinal);
        Assert.Contains("tools=", line, StringComparison.Ordinal);
        Assert.Contains("#1", line, StringComparison.Ordinal);
        Assert.Contains("system=", line, StringComparison.Ordinal);
        Assert.Contains("0:user:", line, StringComparison.Ordinal);
        Assert.Matches("text@\\d+@[0-9a-f]{8}", line);
    }

    [Fact]
    public void TwoBodiesThatDifferInOneMessage_ShareTheChainUpToThatMessageAndDifferFromIt()
    {
        static Dictionary<string, object?> Body(string third) => new()
        {
            ["model"] = "m",
            ["system"] = "s",
            ["tools"] = new[] { new Dictionary<string, object?> { ["name"] = "t" } },
            ["messages"] = new object[]
            {
                new { role = "user", content = new object[] { new { type = "text", text = "one" } } },
                new { role = "assistant", content = new object[] { new { type = "text", text = "two" } } },
                new { role = "user", content = new object[] { new { type = "text", text = third } } },
            }
        };

        var same = AnthropicRequestFingerprint.Describe(Body("three"));
        Assert.Equal(same, AnthropicRequestFingerprint.Describe(Body("three")));

        var other = AnthropicRequestFingerprint.Describe(Body("THREE"));
        Assert.NotEqual(same, other);
        string[] Chains(string text) => text.Split(", ").Select(part => part.Split(" chain ")[1].Split(' ')[0]).ToArray();
        var first = Chains(same);
        var second = Chains(other);
        Assert.Equal(first[0], second[0]);
        Assert.Equal(first[1], second[1]);
        Assert.NotEqual(first[2], second[2]);
        // The tools and system parts are identical, so only the last message (and the chain after it) differs.
        Assert.Equal(same.Split(" messages=")[0], other.Split(" messages=")[0]);
    }

    private static AnthropicChatClient Create(CapturingLoggerFactory loggers, Dictionary<string, string?>? configuration)
    {
        var settings = new ConfigurationBuilder().AddInMemoryCollection(configuration ?? []).Build();
        var factory = new AnthropicChatClientFactory(new FixedHttpClientFactory(), loggerFactory: loggers, configuration: settings);
        return (AnthropicChatClient)factory.CreateClient("anthropic", new Dictionary<string, string> { ["ApiKey"] = "key", ["Model"] = "claude-haiku-5-5" });
    }

    private static Task<ChatResponse> Ask(IChatClient client, string text)
        => client.GetResponseAsync([new ChatMessage(ChatRole.User, text)], cancellationToken: TestContext.Current.CancellationToken);

    private sealed class FixedHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new OkHandler());
    }

    private sealed class OkHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "{\"id\":\"m\",\"model\":\"claude-haiku-5-5\",\"content\":[{\"type\":\"text\",\"text\":\"ok\"}],\"stop_reason\":\"end_turn\",\"usage\":{\"input_tokens\":1,\"output_tokens\":1}}",
                    Encoding.UTF8, "application/json")
            });
    }

    private sealed class CapturingLoggerFactory : ILoggerFactory
    {
        public List<string> Lines { get; } = [];
        public void AddProvider(ILoggerProvider provider) { }
        public ILogger CreateLogger(string categoryName) => new Capture(Lines);
        public void Dispose() { }

        private sealed class Capture(List<string> lines) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
                => lines.Add(formatter(state, exception));
        }
    }
}
