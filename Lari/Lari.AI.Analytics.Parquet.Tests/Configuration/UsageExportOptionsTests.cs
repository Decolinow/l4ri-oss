using Lari.AI.Analytics.Parquet.Configuration;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Analytics.Parquet.Tests.Configuration;

public sealed class UsageExportOptionsTests
{
    private static readonly string Secret = new('s', 40);

    private static IConfiguration Config(params (string Key, string? Value)[] values)
        => new ConfigurationBuilder()
            .AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>($"Billing:Export:{v.Key}", v.Value))
                .Append(new KeyValuePair<string, string?>("Agent:WorkspaceDirectory", Path.Combine(Path.GetTempPath(), "lari-ws"))))
            .Build();

    [Fact]
    public void Defaults_MatchTheSpec()
    {
        var options = UsageExportOptions.FromConfiguration(Config());

        Assert.False(options.Enabled);
        Assert.Equal([UsageExportDataset.Ledger, UsageExportDataset.Generation, UsageExportDataset.Rollup], options.Datasets);
        Assert.Equal(new TimeOnly(2, 30), options.Schedule);
        Assert.Equal("snappy", options.Compression);
        Assert.Equal(250_000, options.MaxRowsPerFile);
        Assert.Equal("usage", options.Prefix);
        Assert.Equal(60, options.GraceMinutes);
        Assert.Equal(
            Path.GetFullPath(Path.Combine(Path.GetTempPath(), "lari-ws", ".lari-system", "export-tmp")),
            options.ResolveTempPath());
    }

    [Fact]
    public void ANullConfiguration_GivesTheDefaults()
        => Assert.False(UsageExportOptions.FromConfiguration(null).Enabled);

    [Fact]
    public void Values_AreRead()
    {
        var options = UsageExportOptions.FromConfiguration(Config(
            ("Enabled", "true"), ("UserKeySecret", Secret), ("Datasets", "rollup, Ledger"), ("Schedule", "04:05"),
            ("Compression", "ZSTD"), ("MaxRowsPerFile", "1000"), ("Prefix", "analytics/usage-v1"), ("TempPath", "tmp/export")));

        Assert.True(options.Enabled);
        Assert.Equal([UsageExportDataset.Rollup, UsageExportDataset.Ledger], options.Datasets);
        Assert.Equal(new TimeOnly(4, 5), options.Schedule);
        Assert.Equal("zstd", options.Compression);
        Assert.Equal(1000, options.MaxRowsPerFile);
        Assert.Equal("analytics/usage-v1", options.Prefix);
        Assert.Equal(Path.GetFullPath(Path.Combine(Path.GetTempPath(), "lari-ws", "tmp", "export")), options.ResolveTempPath());
    }

    [Fact]
    public void AnAbsoluteTempPath_IsKept()
    {
        var absolute = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "lari-export-abs"));
        Assert.Equal(absolute, UsageExportOptions.FromConfiguration(Config(("TempPath", absolute))).ResolveTempPath());
    }

    [Fact]
    public void TheGraceMinutes_AreReadFromTheRollupSetting()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection([new KeyValuePair<string, string?>("Billing:Analytics:Rollups:GraceMinutes", "15")])
            .Build();

        Assert.Equal(15, UsageExportOptions.FromConfiguration(configuration).GraceMinutes);
    }

    [Theory]
    [InlineData("Datasets", "ledger,ledger", "Billing:Export:Datasets")]
    [InlineData("Datasets", "ledger,sessions", "Billing:Export:Datasets")]
    [InlineData("Datasets", "1", "Billing:Export:Datasets")]
    [InlineData("Schedule", "2:30pm", "Billing:Export:Schedule")]
    [InlineData("Schedule", "24:00", "Billing:Export:Schedule")]
    [InlineData("Compression", "gzip", "Billing:Export:Compression")]
    [InlineData("MaxRowsPerFile", "999", "Billing:Export:MaxRowsPerFile")]
    [InlineData("MaxRowsPerFile", "5000001", "Billing:Export:MaxRowsPerFile")]
    [InlineData("MaxRowsPerFile", "many", "Billing:Export:MaxRowsPerFile")]
    [InlineData("Enabled", "yes", "Billing:Export:Enabled")]
    [InlineData("Prefix", "a/../b", "Billing:Export:Prefix")]
    [InlineData("Prefix", "/usage", "Billing:Export:Prefix")]
    [InlineData("Prefix", "us age", "Billing:Export:Prefix")]
    [InlineData("Prefix", "usage/", "Billing:Export:Prefix")]
    [InlineData("Prefix", "a=b", "Billing:Export:Prefix")]
    public void AValueOutsideItsRange_NamesTheKey(string key, string value, string expectedKey)
    {
        var exception = Assert.Throws<InvalidOperationException>(() => UsageExportOptions.FromConfiguration(Config((key, value))));
        Assert.Contains(expectedKey, exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ThePrefix_AtSixtyFourCharactersPasses_AndAtSixtyFiveFails()
    {
        Assert.Equal(64, UsageExportOptions.FromConfiguration(Config(("Prefix", new string('p', 64)))).Prefix.Length);
        Assert.Throws<InvalidOperationException>(() => UsageExportOptions.FromConfiguration(Config(("Prefix", new string('p', 65)))));
    }

    [Fact]
    public void GraceMinutesOutsideItsRange_AreRefused()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection([new KeyValuePair<string, string?>("Billing:Analytics:Rollups:GraceMinutes", "1441")])
            .Build();

        var exception = Assert.Throws<InvalidOperationException>(() => UsageExportOptions.FromConfiguration(configuration));
        Assert.Contains("GraceMinutes", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("0123456789012345678901234567890")] // 31 characters
    public void EnablingWithoutASecretOfThirtyTwoCharacters_Fails_AndNeverEchoesTheSecret(string? secret)
    {
        var exception = Assert.Throws<InvalidOperationException>(
            () => UsageExportOptions.FromConfiguration(Config(("Enabled", "true"), ("UserKeySecret", secret))));

        Assert.Contains("Billing:Export:UserKeySecret", exception.Message, StringComparison.Ordinal);
        if (!string.IsNullOrEmpty(secret))
        {
            Assert.DoesNotContain(secret, exception.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void ASecretOfThirtyTwoCharacters_Passes_AndTheSecretIsNotNeededWhileDisabled()
    {
        Assert.True(UsageExportOptions.FromConfiguration(Config(("Enabled", "true"), ("UserKeySecret", new string('k', 32)))).Enabled);
        Assert.False(UsageExportOptions.FromConfiguration(Config(("Enabled", "false"))).Enabled);
    }

    [Fact]
    public void TheDescriptor_IsRegisteredUnderTheExportCategory_WithReadOnlyParameters()
    {
        var services = new ServiceCollection().AddLariUsageExport(Config());
        using var provider = services.BuildServiceProvider();

        var descriptor = Assert.Single(provider.GetServices<ModuleDescriptor>());
        Assert.Equal(("usage-export-parquet", ModuleCategory.Export), (descriptor.Name, descriptor.Category));
        Assert.Equal(["Prefix", "Schedule", "Compression"], descriptor.Parameters.Select(p => p.Name));
        Assert.All(descriptor.Parameters, p => Assert.True(p.IsReadOnly));
        Assert.NotNull(provider.GetRequiredService<UsageExportOptions>());
    }

    [Fact]
    public void AddLariUsageExport_FailsAtStartupOnABadValue()
        => Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddLariUsageExport(Config(("Compression", "lz4"))));
}
