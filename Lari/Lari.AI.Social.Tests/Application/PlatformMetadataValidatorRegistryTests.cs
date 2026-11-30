using Lari.AI.Social.Application;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Social.Tests.Application;

public sealed class PlatformMetadataValidatorRegistryTests
{
    private static Dictionary<string, string> Metadata(params (string Key, string Value)[] entries)
        => entries.ToDictionary(e => e.Key, e => e.Value);

    [Fact]
    public void UnknownNetwork_IsValid()
    {
        var registry = new PlatformMetadataValidatorRegistry([new ShoutValidator()]);

        Assert.True(registry.Validate("mastodon", Metadata(("shout.volume", "loud"))).IsValid);
    }

    [Fact]
    public void NullMetadata_IsValid()
    {
        var registry = new PlatformMetadataValidatorRegistry([new ShoutValidator()]);

        Assert.True(registry.Validate("shout", null).IsValid);
    }

    [Fact]
    public void KeysOfAnotherNetwork_AreIgnored()
    {
        var registry = new PlatformMetadataValidatorRegistry([new ShoutValidator()]);

        Assert.True(registry.Validate("shout", Metadata(("other.volume", "loud"))).IsValid);
    }

    [Theory]
    [InlineData("shout")]
    [InlineData("SHOUT")]
    [InlineData("  Shout ")]
    public void Network_IsComparedTrimmedAndIgnoringCase(string network)
    {
        var registry = new PlatformMetadataValidatorRegistry([new ShoutValidator()]);

        var result = registry.Validate(network, Metadata(("shout.volume", "loud")));

        Assert.Equal("invalid_shout_volume", result.First?.Code);
    }

    [Fact]
    public void TwoValidatorsForTheSameNetwork_FailWhenTheRegistryIsBuilt()
    {
        var exception = Assert.Throws<InvalidOperationException>(
            () => new PlatformMetadataValidatorRegistry([new ShoutValidator(), new ShoutValidator()]));

        Assert.Contains("shout", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AddPlatformMetadataValidator_CalledTwice_RegistersOneValidatorAndOneRegistry()
    {
        var services = new ServiceCollection();
        services.AddPlatformMetadataValidation();
        services.AddPlatformMetadataValidator<ShoutValidator>();
        services.AddPlatformMetadataValidation();
        services.AddPlatformMetadataValidator<ShoutValidator>();

        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true });

        Assert.Single(provider.GetServices<IPlatformMetadataValidator>());
        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(PlatformMetadataValidatorRegistry));
        Assert.Same(provider.GetRequiredService<PlatformMetadataValidatorRegistry>(), provider.GetRequiredService<PlatformMetadataValidatorRegistry>());
    }

    [Fact]
    public void RegistryResolvedFromTheContainer_ValidatesRegisteredNetworks()
    {
        var services = new ServiceCollection();
        services.AddPlatformMetadataValidation();
        services.AddPlatformMetadataValidator<ShoutValidator>();
        services.AddPlatformMetadataValidator<WhisperValidator>();

        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true });
        var registry = provider.GetRequiredService<PlatformMetadataValidatorRegistry>();

        Assert.Equal("invalid_shout_volume", registry.Validate("shout", Metadata(("shout.volume", "loud"))).First?.Code);
        Assert.Equal("invalid_whisper", registry.Validate("whisper", Metadata(("whisper.x", "y"))).First?.Code);
    }

    private sealed class ShoutValidator : IPlatformMetadataValidator
    {
        public string Network => "shout";

        public void Validate(IReadOnlyDictionary<string, string>? metadata, ICollection<PlatformMetadataIssue> issues)
        {
            if (metadata is not null && metadata.ContainsKey("shout.volume"))
            {
                issues.Add(new("shout.volume", "invalid_shout_volume", "shout.volume is not accepted."));
            }
        }
    }

    private sealed class WhisperValidator : IPlatformMetadataValidator
    {
        public string Network => "whisper";

        public void Validate(IReadOnlyDictionary<string, string>? metadata, ICollection<PlatformMetadataIssue> issues)
        {
            if (metadata is not null && metadata.ContainsKey("whisper.x"))
            {
                issues.Add(new("whisper.x", "invalid_whisper", "whisper.x is not accepted."));
            }
        }
    }
}
