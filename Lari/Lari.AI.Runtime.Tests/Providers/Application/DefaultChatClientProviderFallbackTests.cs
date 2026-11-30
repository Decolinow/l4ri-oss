using Lari.AI.Runtime.Providers.Application;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Providers.Application;

public sealed class DefaultChatClientProviderFallbackTests
{
    [Fact]
    public void GetClient_UnregisteredName_FallsBackToDefaultAndLogsWarning()
    {
        var defaultClient = new Mock<IChatClient>().Object;
        var logger = new CapturingLogger<DefaultChatClientProvider>();
        var provider = new DefaultChatClientProvider(defaultClient, logger);

        var resolved = provider.GetClient("missing-client");

        Assert.Same(defaultClient, resolved);
        var warning = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Warning, warning.Level);
        Assert.Contains("missing-client", warning.Message);
    }

    [Fact]
    public void GetClient_RegisteredName_DoesNotWarn()
    {
        var registered = new Mock<IChatClient>().Object;
        var logger = new CapturingLogger<DefaultChatClientProvider>();
        var provider = new DefaultChatClientProvider(logger: logger);
        provider.RegisterClient("gpt", registered);

        Assert.Same(registered, provider.GetClient("gpt"));
        Assert.Empty(logger.Entries);
    }

    [Fact]
    public void GetClient_WithoutName_UsesDefaultSilently()
    {
        var defaultClient = new Mock<IChatClient>().Object;
        var logger = new CapturingLogger<DefaultChatClientProvider>();
        var provider = new DefaultChatClientProvider(defaultClient, logger);

        Assert.Same(defaultClient, provider.GetClient());
        Assert.Empty(logger.Entries);
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
            => Entries.Add((logLevel, formatter(state, exception)));
    }
}
