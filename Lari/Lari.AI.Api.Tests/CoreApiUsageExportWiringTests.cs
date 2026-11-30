using Lari.AI.Analytics.Parquet.Configuration;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Runtime.Billing.Application;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Api.Tests;

/// <summary>
/// Host wiring of the Parquet usage export in <c>Lari.AI.Api</c> (<c>Program.cs</c> calls <c>AddLariUsageExport</c>) and of the raw-row
/// retention that depends on it: the host starts with the export module and its options registered, takes its values from
/// <c>Billing:Export:*</c>, stops at startup on a bad export value, and refuses a <c>Billing:Analytics:Retention:RawDays</c> above 0
/// without the daily rollups and the export of both raw datasets. Nothing here needs a durable store or Docker.
/// </summary>
public sealed class CoreApiUsageExportWiringTests
{
    private static readonly string Secret = new('k', 32);

    private static CoreApiFactory Host(params (string Key, string Value)[] settings)
        => new() { Settings = settings.ToDictionary(setting => setting.Key, setting => (string?)setting.Value) };

    [Fact]
    public void TheHost_RegistersTheExportModuleAndItsOptions_SwitchedOffByDefault()
    {
        using var factory = Host();
        using var client = factory.CreateClient();

        var descriptor = Assert.Single(
            factory.Services.GetServices<ModuleDescriptor>(),
            candidate => candidate.Name == "usage-export-parquet");
        Assert.Equal(ModuleCategory.Export, descriptor.Category);
        var options = factory.Services.GetRequiredService<UsageExportOptions>();
        Assert.False(options.Enabled);
    }

    [Fact]
    public void TheHost_ReadsTheExportSettingsFromTheBillingExportSection()
    {
        using var factory = Host(
            ("Billing:Export:Enabled", "true"),
            ("Billing:Export:UserKeySecret", Secret),
            ("Billing:Export:Compression", "zstd"),
            ("Billing:Export:Prefix", "wiring-test"));
        using var client = factory.CreateClient();

        var options = factory.Services.GetRequiredService<UsageExportOptions>();
        Assert.True(options.Enabled);
        Assert.Equal("zstd", options.Compression);
        Assert.Equal("wiring-test", options.Prefix);
    }

    [Fact]
    public void ABadExportValue_StopsTheHostAtStartup()
    {
        using var factory = Host(("Billing:Export:Compression", "lz4"));

        var exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains("Billing:Export:Compression", exception.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void TheRetention_WithoutTheExport_RefusesToStartTheHost()
    {
        using var factory = Host(("Billing:Analytics:Retention:RawDays", "60"), ("Billing:Analytics:Rollups:Enabled", "true"));

        var exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains("Retention:RawDays", exception.ToString(), StringComparison.Ordinal);
        Assert.Contains("usage export", exception.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void TheRetention_WithTheExportOfOnlyOneRawDataset_RefusesToStartTheHost()
    {
        using var factory = Host(
            ("Billing:Analytics:Retention:RawDays", "60"),
            ("Billing:Analytics:Rollups:Enabled", "true"),
            ("Billing:Export:Enabled", "true"),
            ("Billing:Export:UserKeySecret", Secret),
            ("Billing:Export:Datasets", "ledger,rollup"));

        var exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains("usage export", exception.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void TheRetention_WithoutTheDailyRollups_RefusesToStartTheHost()
    {
        using var factory = Host(
            ("Billing:Analytics:Retention:RawDays", "60"),
            ("Billing:Analytics:Rollups:Enabled", "false"),
            ("Billing:Export:Enabled", "true"),
            ("Billing:Export:UserKeySecret", Secret));

        var exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains("daily rollups", exception.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void TheRetention_WithTheRollupsAndTheExportOfBothRawDatasets_StartsTheHost()
    {
        using var factory = Host(
            ("Billing:Analytics:Retention:RawDays", "60"),
            ("Billing:Analytics:Rollups:Enabled", "true"),
            ("Billing:Export:Enabled", "true"),
            ("Billing:Export:UserKeySecret", Secret));
        using var client = factory.CreateClient();

        var analytics = factory.Services.GetRequiredService<UsageAnalyticsOptions>();
        Assert.Equal(60, analytics.RetentionRawDays);
        Assert.True(analytics.RetentionExportAvailable);
        Assert.True(factory.Services.GetRequiredService<UsageExportOptions>().Enabled);
    }
}
