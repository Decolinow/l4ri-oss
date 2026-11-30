
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Lari.AI.Providers.LocalEcho.Tests;

/// <summary>The offline provider is opt-in, and an empty or malformed setting (a Compose default) never stops the host.</summary>
public sealed class LocalEchoSelectionTests
{
    private static bool Selected(params (string Key, string? Value)[] values)
        => LocalEchoServiceExtensions.IsSelected(new ConfigurationBuilder()
            .AddInMemoryCollection(values.ToDictionary(v => v.Key, v => v.Value))
            .Build());

    [Theory]
    [InlineData("true", true)]
    [InlineData(" True ", true)]
    [InlineData("false", false)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData("not-a-bool", false)]
    public void Enabled_IsParsedLeniently(string value, bool expected)
        => Assert.Equal(expected, Selected(("Lari:Providers:LocalEcho:Enabled", value)));

    [Fact]
    public void NothingConfigured_IsNotSelected() => Assert.False(Selected());

    [Fact]
    public void PinningTheDefaultAgentSelectsIt() => Assert.True(Selected(("DefaultAgent:ChatClientName", "local-echo")));
}
