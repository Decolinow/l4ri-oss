using Lari.AI.Channels.Application;
using Lari.AI.Channels.Domain;
using Lari.AI.Channels.Email.Configuration;
using Lari.AI.Channels.Ports;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace Lari.AI.Channels.Email.Tests;

/// <summary>The email tuning keys are bound from <c>Modules:email:*</c> with the <c>EMAIL_*</c> fallback and validated.</summary>
public sealed class EmailOptionsBindingTests
{
    private static ServiceProvider Build(Dictionary<string, string?> values)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddLogging();
        services.AddEmail(configuration);
        return services.BuildServiceProvider();
    }

    private static EmailOptions Options(ServiceProvider provider) => provider.GetRequiredService<IOptions<EmailOptions>>().Value;

    [Fact]
    public void ModuleKeyReachesTheOptions()
        => Assert.Equal(100, Options(Build(new() { ["Modules:email:MaxMessageCharacters"] = "100" })).MaxMessageCharacters);

    [Fact]
    public void EnvironmentNameIsTheFallbackAndTheModuleKeyWins()
    {
        Assert.Equal(7, Options(Build(new() { ["EMAIL_MAX_MESSAGE_CHARACTERS"] = "7" })).MaxMessageCharacters);
        Assert.Equal(100, Options(Build(new() { ["EMAIL_MAX_MESSAGE_CHARACTERS"] = "7", ["Modules:email:MaxMessageCharacters"] = "100" })).MaxMessageCharacters);
    }

    [Fact]
    public void WithNoKeySetTheDefaultIsKept()
        => Assert.Equal((4_000, 15), (Options(Build([])).MaxMessageCharacters, Options(Build([])).RequestTimeoutSeconds));

    [Fact]
    public void RequestTimeoutIsBoundFromTheModuleKeyAndRangeChecked()
    {
        Assert.Equal(3, Options(Build(new() { ["Modules:email:RequestTimeoutSeconds"] = "3" })).RequestTimeoutSeconds);
        var exception = Assert.Throws<OptionsValidationException>(() => Options(Build(new() { ["EMAIL_REQUEST_TIMEOUT_SECONDS"] = "0" })));
        Assert.Contains("Modules:email:RequestTimeoutSeconds", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("100001")]
    public void MalformedOrOutOfRangeValueFailsValidationAndNamesTheKey(string value)
    {
        var provider = Build(new() { ["Modules:email:MaxMessageCharacters"] = value, ["Modules:email:ApiKey"] = "SG.secret-key" });

        var exception = Assert.Throws<OptionsValidationException>(() => Options(provider));

        Assert.Contains("Modules:email:MaxMessageCharacters", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("SG.secret-key", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ConfiguredLimitRefusesAMessageOneCharacterOverIt()
    {
        var provider = Build(new()
        {
            ["Modules:email:MaxMessageCharacters"] = "100",
            ["Modules:email:FromAddress"] = "noreply@lari.test",
            ["Modules:email:ApiKey"] = "SG.key",
        });
        var sender = provider.GetRequiredService<IChannelOutboundSender>();

        var result = await sender.SendAsync(
            new OutboundChannelMessage("email", "account-1", "recipient@example.com", new string('a', 101), IdempotencyKey: "k-1"),
            TestContext.Current.CancellationToken);

        Assert.False(result.IsSuccess);
        Assert.Contains("cannot exceed 100 characters", result.ErrorDescription, StringComparison.Ordinal);
    }
}
