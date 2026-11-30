using Lari.AI.Testing.Http;
using Xunit;

namespace Lari.AI.Providers.ElevenLabs.Tests.Live;

/// <summary>Deterministic tests of the opt-in gate shared by the live contract tests. They use a fake environment.</summary>
public sealed class LiveContractSettingsTests
{
    private static LiveContractSettings Load(IDictionary<string, string> env, string provider = "elevenlabs")
        => LiveContractSettings.Load(provider, name => env.TryGetValue(name, out var value) ? value : null);

    [Fact]
    public void EmptyEnvironmentSkipsAndNamesTheSwitch()
    {
        var gate = Load(new Dictionary<string, string>()).Evaluate(0);

        Assert.False(gate.CanRun);
        Assert.Contains("LARI_TEST_LIVE_ELEVENLABS=1", gate.SkipReason);
    }

    [Theory]
    [InlineData("true")]
    [InlineData("0")]
    [InlineData("")]
    public void OnlyTheExactValueOneEnables(string value)
    {
        var gate = Load(new Dictionary<string, string>
        {
            ["LARI_TEST_LIVE_ELEVENLABS"] = value,
            ["LARI_TEST_LIVE_ELEVENLABS_API_KEY"] = "k"
        }).Evaluate(0);

        Assert.False(gate.CanRun);
    }

    [Fact]
    public void EnabledWithoutAKeySkipsAndNamesTheKeyVariable()
    {
        var gate = Load(new Dictionary<string, string> { ["LARI_TEST_LIVE_ELEVENLABS"] = "1" }).Evaluate(0);

        Assert.False(gate.CanRun);
        Assert.Contains("LARI_TEST_LIVE_ELEVENLABS_API_KEY", gate.SkipReason);
    }

    [Fact]
    public void EnabledWithAKeyRunsWithinTheDefaultCap()
    {
        var settings = Load(new Dictionary<string, string>
        {
            ["LARI_TEST_LIVE_ELEVENLABS"] = "1",
            ["LARI_TEST_LIVE_ELEVENLABS_API_KEY"] = " key-value "
        });

        Assert.True(settings.Evaluate(LiveContractSettings.DefaultMaxCostUsd).CanRun);
        Assert.Equal("key-value", settings.ApiKey);
        Assert.Equal(TimeSpan.FromSeconds(LiveContractSettings.DefaultMaxSeconds), settings.MaxDuration);
    }

    [Fact]
    public void AnEstimateAboveTheCapSkipsUntilTheCapIsRaised()
    {
        var env = new Dictionary<string, string>
        {
            ["LARI_TEST_LIVE_FAL"] = "1",
            ["LARI_TEST_LIVE_FAL_API_KEY"] = "k"
        };

        var blocked = Load(env, "fal").Evaluate(0.5m);
        env["LARI_TEST_LIVE_FAL_MAX_COST_USD"] = "0.75";
        var allowed = Load(env, "fal").Evaluate(0.5m);

        Assert.False(blocked.CanRun);
        Assert.Contains("LARI_TEST_LIVE_FAL_MAX_COST_USD", blocked.SkipReason);
        Assert.True(allowed.CanRun);
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("-1")]
    [InlineData("")]
    public void AnInvalidCapFallsBackToTheTinyDefault(string value)
    {
        var settings = Load(new Dictionary<string, string>
        {
            ["LARI_TEST_LIVE_HEYGEN_MAX_COST_USD"] = value,
            ["LARI_TEST_LIVE_HEYGEN_MAX_SECONDS"] = value
        }, "heygen");

        Assert.Equal(LiveContractSettings.DefaultMaxCostUsd, settings.MaxCostUsd);
        Assert.Equal(TimeSpan.FromSeconds(LiveContractSettings.DefaultMaxSeconds), settings.MaxDuration);
    }

    [Fact]
    public void TheTimeCapIsConfigurable()
    {
        var settings = Load(new Dictionary<string, string> { ["LARI_TEST_LIVE_ELEVENLABS_MAX_SECONDS"] = "5" });

        Assert.Equal(TimeSpan.FromSeconds(5), settings.MaxDuration);
    }

    [Fact]
    public void TheKeyIsNeverPrintedOrPartOfASkipReason()
    {
        var settings = Load(new Dictionary<string, string>
        {
            ["LARI_TEST_LIVE_ELEVENLABS"] = "1",
            ["LARI_TEST_LIVE_ELEVENLABS_API_KEY"] = "super-secret-key"
        });

        Assert.DoesNotContain("super-secret-key", settings.ToString());
        Assert.DoesNotContain("super-secret-key", settings.Evaluate(999).SkipReason);
    }

    [Fact]
    public void ReadingTheKeyWithoutOneThrowsAndNamesOnlyTheVariable()
    {
        var settings = Load(new Dictionary<string, string>());

        var error = Assert.Throws<InvalidOperationException>(() => settings.ApiKey);
        Assert.Contains("LARI_TEST_LIVE_ELEVENLABS_API_KEY", error.Message);
    }

    [Fact]
    public void ProviderNamesAreNormalizedIntoVariableNames()
    {
        Assert.Equal("LARI_TEST_LIVE_MY_PROVIDER", LiveContractSettings.EnableVariable("my-provider"));
    }
}
