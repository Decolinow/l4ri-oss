using Lari.AI.Distribution.Redis.Runs;
using Xunit;

namespace Lari.AI.Distribution.Redis.Tests.Runs;

public sealed class RedisEventBusOptionsTests
{
    [Fact]
    public void TheDefaultsAreValid()
    {
        var options = new RedisEventBusOptions();

        options.Validate();

        Assert.Empty(options.Problems());
    }

    [Theory]
    [InlineData(nameof(RedisEventBusOptions.RunStreamMaxLength), 99)]
    [InlineData(nameof(RedisEventBusOptions.RunStreamMaxLength), 50_001)]
    [InlineData(nameof(RedisEventBusOptions.AllRunsStreamMaxLength), 999)]
    [InlineData(nameof(RedisEventBusOptions.AllRunsStreamMaxLength), 1_000_001)]
    [InlineData(nameof(RedisEventBusOptions.FeedPartitions), 0)]
    [InlineData(nameof(RedisEventBusOptions.FeedPartitions), 65)]
    [InlineData(nameof(RedisEventBusOptions.HighWatermarkPercent), 49)]
    [InlineData(nameof(RedisEventBusOptions.HighWatermarkPercent), 100)]
    public void AnIntegerOutsideItsRange_IsReportedByName(string property, int value)
    {
        var options = new RedisEventBusOptions();
        typeof(RedisEventBusOptions).GetProperty(property)!.SetValue(options, value);

        var problems = options.Problems();

        Assert.Contains(problems, problem => problem.Contains(property, StringComparison.Ordinal));
        Assert.Contains(property, Assert.Throws<InvalidOperationException>(options.Validate).Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(nameof(RedisEventBusOptions.TerminalRetention), "00:00:09")]
    [InlineData(nameof(RedisEventBusOptions.TerminalRetention), "7.00:00:01")]
    [InlineData(nameof(RedisEventBusOptions.ActiveRetention), "00:04:59")]
    [InlineData(nameof(RedisEventBusOptions.ActiveRetention), "1.00:00:01")]
    [InlineData(nameof(RedisEventBusOptions.FenceRetention), "00:59:59")]
    [InlineData(nameof(RedisEventBusOptions.FenceRetention), "30.00:00:01")]
    [InlineData(nameof(RedisEventBusOptions.MemoryPollInterval), "00:00:04")]
    [InlineData(nameof(RedisEventBusOptions.MemoryPollInterval), "00:05:01")]
    [InlineData(nameof(RedisEventBusOptions.FeedClaimIdle), "00:00:09")]
    [InlineData(nameof(RedisEventBusOptions.FeedClaimIdle), "01:00:01")]
    public void ADurationOutsideItsRange_IsReportedByName(string property, string value)
    {
        var options = new RedisEventBusOptions();
        typeof(RedisEventBusOptions).GetProperty(property)!.SetValue(
            options, TimeSpan.Parse(value, System.Globalization.CultureInfo.InvariantCulture));

        Assert.Contains(options.Problems(), problem => problem.Contains(property, StringComparison.Ordinal));
    }

    [Fact]
    public void TheHardCapMustBeTenTimesTheSoftCap()
    {
        var options = new RedisEventBusOptions { AllRunsStreamMaxLength = 20_000, FeedHardMaxLength = 199_999 };

        Assert.Contains(options.Problems(), problem => problem.Contains(nameof(RedisEventBusOptions.FeedHardMaxLength), StringComparison.Ordinal));
        options.FeedHardMaxLength = 200_000;
        Assert.Empty(options.Problems());
    }

    [Theory]
    [InlineData("")]
    [InlineData("bad group")]
    [InlineData("bad:group")]
    public void TheGroupNameIsLettersDigitsAndDashes(string group)
    {
        var options = new RedisEventBusOptions { FeedGroup = group };

        Assert.Contains(options.Problems(), problem => problem.Contains(nameof(RedisEventBusOptions.FeedGroup), StringComparison.Ordinal));
    }

    [Fact]
    public void EveryProblemIsListedInOneMessage()
    {
        var options = new RedisEventBusOptions { RunStreamMaxLength = 1, FeedPartitions = 0, HighWatermarkPercent = 10, FeedGroup = "x y" };

        var message = Assert.Throws<InvalidOperationException>(options.Validate).Message;

        Assert.Contains(nameof(RedisEventBusOptions.RunStreamMaxLength), message, StringComparison.Ordinal);
        Assert.Contains(nameof(RedisEventBusOptions.FeedPartitions), message, StringComparison.Ordinal);
        Assert.Contains(nameof(RedisEventBusOptions.HighWatermarkPercent), message, StringComparison.Ordinal);
        Assert.Contains(nameof(RedisEventBusOptions.FeedGroup), message, StringComparison.Ordinal);
        Assert.Contains("Lari:Redis:EventBus", message, StringComparison.Ordinal);
    }
}
