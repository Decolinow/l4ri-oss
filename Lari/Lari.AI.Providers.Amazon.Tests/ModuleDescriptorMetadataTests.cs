using Lari.AI.Core.Modules.Domain;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Providers.Amazon.Tests;

/// <summary>The declared types, choices and formats of the module parameters are consistent and accept their own defaults.</summary>
public sealed class ModuleDescriptorMetadataTests
{
    private static IReadOnlyList<ModuleDescriptor> Descriptors()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddBedrockChatClient();
        return services.BuildServiceProvider().GetServices<ModuleDescriptor>().ToList();
    }

    private static ModuleDescriptor Descriptor(string name) => Descriptors().Single(descriptor => descriptor.Name == name);

    [Fact]
    public void EveryParameterAcceptsItsOwnDefaultAndDeclaresItsLimits()
    {
        foreach (var module in new[] { "amazon" })
        {
            foreach (var parameter in Descriptor(module).Parameters.Where(p => !p.IsSecret))
            {
                var label = $"{module}.{parameter.Name}";
                if (!string.IsNullOrEmpty(parameter.DefaultValue))
                {
                    Assert.True(ModuleParameterTypes.Validate(parameter, parameter.DefaultValue) is null, $"{label}: the default is rejected");
                }

                if (parameter.Type is ModuleParameterType.Int or ModuleParameterType.Decimal)
                {
                    Assert.True(parameter.Min is not null, $"{label}: numeric parameter without a lower bound");
                }

                if (parameter.Type == ModuleParameterType.Enum)
                {
                    Assert.True(parameter.AllowedValues is { Count: > 0 } || parameter.OptionsSource is not null, $"{label}: enum without choices");
                }

                if (parameter.ValidationPattern is not null)
                {
                    Assert.False(string.IsNullOrWhiteSpace(parameter.FormatHint), $"{label}: a format pattern needs a hint");
                }
            }
        }
    }

    [Fact]
    public void Regions_AreKnownToTheAwsSdkAndTheFormatAcceptsOthers()
    {
        var region = Descriptor("amazon").Parameters.Single(p => p.Name == "Region");

        foreach (var option in region.AllowedValues!)
        {
            Assert.NotEqual("Unknown", global::Amazon.RegionEndpoint.GetBySystemName(option.Value).DisplayName);
        }

        Assert.Null(ModuleParameterTypes.Validate(region, "il-central-1"));
        Assert.NotNull(ModuleParameterTypes.Validate(region, "useast1"));
    }

    [Fact]
    public void ServiceTier_IsAgentOverridableBecauseCostRecordingPricesTheResolvedTier()
    {
        var tier = Descriptor("amazon").Parameters.Single(p => p.Name == "ServiceTier");

        Assert.True(tier.AgentOverridable);

        var evaluation = Lari.AI.Core.Agents.Domain.AgentProviderOptions.Evaluate(
            Descriptor("amazon"),
            new Dictionary<string, string> { ["ServiceTier"] = "priority" });
        Assert.Equal("priority", evaluation.Applied["ServiceTier"]);
        Assert.DoesNotContain(evaluation.Issues, issue => issue.Key == "ServiceTier");
    }

    [Fact]
    public void Latency_IsOperatorOnlyBecauseItsOwnPriceIsNotRecorded()
    {
        var latency = Descriptor("amazon").Parameters.Single(p => p.Name == "Latency");

        Assert.False(latency.AgentOverridable);

        var evaluation = Lari.AI.Core.Agents.Domain.AgentProviderOptions.Evaluate(
            Descriptor("amazon"),
            new Dictionary<string, string> { ["Latency"] = "optimized" });
        Assert.DoesNotContain("Latency", evaluation.Applied.Keys);
        Assert.Contains(evaluation.Issues, issue => issue.Key == "Latency"
            && issue.Kind == Lari.AI.Core.Agents.Domain.AgentProviderOptionIssueKind.NotOverridable);
    }

    [Fact]
    public void GuardrailVersion_IsDraftOrANumber()
    {
        var version = Descriptor("amazon").Parameters.Single(p => p.Name == "GuardrailVersion");

        Assert.Null(ModuleParameterTypes.Validate(version, "DRAFT"));
        Assert.Null(ModuleParameterTypes.Validate(version, "3"));
        Assert.NotNull(ModuleParameterTypes.Validate(version, "latest"));
    }

    [Fact]
    public void MaxRetries_IsAgentOverridableAndOnlyLowerable()
    {
        var retries = Descriptor("amazon").Parameters.Single(p => p.Name == "MaxRetries");

        Assert.True(retries.AgentOverridable);
        Assert.True(retries.AgentOverrideCeiling);
    }

    [Fact]
    public void TheSharedProfileIsSetByHostConfigurationOnly()
        => Assert.True(Descriptor("amazon").Parameters.Single(parameter => parameter.Name == "ProfileName").IsReadOnly);
}
