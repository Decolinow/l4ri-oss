using Lari.AI.Core.Tools.Domain;
using Lari.AI.Runtime.Tools.BuiltIn;
using Lari.AI.Runtime.Tools.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Runtime.Tests.Tools.Domain;

public class SystemToolsTests
{
    private readonly SystemTools _tools = new();

    [Theory]
    [InlineData("LARI_ENCRYPTION_KEY")]
    [InlineData("OPENROUTER_API_KEY")]
    [InlineData("AWS_SECRET_KEY")]
    [InlineData("AWS_SECRET_ACCESS_KEY")]
    [InlineData("DB_PASSWORD")]
    [InlineData("ZAI_API_KEY")]
    [InlineData("JWT_TOKEN")]
    [InlineData("MONGO_CONNECTIONSTRING")]
    [InlineData("api_key")] // case-insensitive
    public void GetEnvironmentVariable_SecretLikeName_IsBlockedRegardlessOfWhetherItIsSet(string name)
    {
        var result = ToolText.Run(() => _tools.GetEnvironmentVariable(name));

        Assert.StartsWith("Error: Access to environment variable", result);
        Assert.DoesNotContain("is not set", result);
    }

    [Fact]
    public async Task ToolRegistry_GetEnvironmentVariable_RequiresApprovalAndPrivilegedRisk()
    {
        var registry = new InMemoryToolRegistry();
        await registry.RegisterAsync(_tools, cancellationToken: TestContext.Current.CancellationToken);

        var descriptors = await registry.ListAsync(new ToolQuery(), cancellationToken: TestContext.Current.CancellationToken);

        var descriptor = descriptors.Single(tool => tool.Name == "get_environment_variable");
        Assert.Equal(ToolRisk.Privileged, descriptor.Risk);
        Assert.True(descriptor.RequiresApproval);
    }

    [Theory]
    [InlineData("Asia/Tokyo", "+09:00")]
    [InlineData("Asia/Kolkata", "+05:30")]
    [InlineData(" UTC ", "+00:00")]
    public void GetCurrentDateTime_WithATimeZone_ReturnsThatLocalTimeWithItsOffset(string timeZone, string offset)
    {
        var before = DateTimeOffset.UtcNow.AddSeconds(-1);

        var result = _tools.GetCurrentDateTime(timeZone);

        var iso = result.Split('\n').Single(line => line.StartsWith("ISO 8601: ", StringComparison.Ordinal))["ISO 8601: ".Length..];
        var local = DateTimeOffset.Parse(iso, System.Globalization.CultureInfo.InvariantCulture);
        Assert.EndsWith(offset, iso, StringComparison.Ordinal);
        Assert.InRange(local.UtcDateTime, before.UtcDateTime, DateTime.UtcNow);
        Assert.Contains($"UTC offset: {offset}", result);
        Assert.Contains($"Time zone: {timeZone.Trim()}", result);
    }

    [Fact]
    public void GetCurrentDateTime_WithAnUnknownTimeZone_IsRefused()
    {
        var result = ToolText.Run(() => _tools.GetCurrentDateTime("Mars/Olympus_Mons"));

        Assert.StartsWith("Error: Unknown time zone 'Mars/Olympus_Mons'", result);
    }

    [Fact]
    public async Task ToolRegistry_GetCurrentDateTime_TakesAnOptionalTimeZone()
    {
        var registry = new InMemoryToolRegistry();
        await registry.RegisterAsync(_tools, cancellationToken: TestContext.Current.CancellationToken);

        var descriptors = await registry.ListAsync(new ToolQuery(), cancellationToken: TestContext.Current.CancellationToken);

        var schema = System.Text.Json.Nodes.JsonNode.Parse(descriptors.Single(tool => tool.Name == "get_current_datetime").InputSchemaJson!)!;
        Assert.NotNull(schema["properties"]!["timeZone"]);
        Assert.Null(schema["required"]);
    }

    [Fact]
    public void GetCurrentDateTime_ReturnsNonEmptyString()
    {
        var result = _tools.GetCurrentDateTime();
        Assert.False(string.IsNullOrWhiteSpace(result));
        Assert.Contains("UTC", result);
    }

    [Fact]
    public void GetSystemInformation_ReturnsNonEmptyString()
    {
        var result = _tools.GetSystemInformation();
        Assert.False(string.IsNullOrWhiteSpace(result));
        Assert.Contains("User:", result);
        Assert.Contains("OS:", result);
    }

    [Fact]
    public void GetEnvironmentVariable_Existing_ReturnsValue()
    {
        var result = _tools.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(result) || result.Contains("is not set"))
        {
            result = _tools.GetEnvironmentVariable("Path");
        }

        Assert.False(string.IsNullOrWhiteSpace(result));
        Assert.DoesNotContain("is not set", result);
    }

    [Fact]
    public void GetEnvironmentVariable_NonExisting_ReturnsErrorMessage()
    {
        var tools = new SystemTools(["NON_EXISTING_VAR_12345"]);

        var result = tools.GetEnvironmentVariable("NON_EXISTING_VAR_12345");
        Assert.Contains("is not set", result);
    }

    [Theory]
    [InlineData("CONNECTION_STRING")]
    [InlineData("DATABASE_URL")]
    [InlineData("LARI_UNLISTED_SETTING")]
    public void GetEnvironmentVariable_NameNotOnTheAllowlist_IsBlockedEvenWhenItHoldsAValue(string name)
    {
        const string secret = "s3cr3t-connection-value";
        Environment.SetEnvironmentVariable(name, secret);
        try
        {
            var result = ToolText.Run(() => _tools.GetEnvironmentVariable(name));

            Assert.StartsWith("Error: Access to environment variable", result);
            Assert.DoesNotContain(secret, result);
        }
        finally
        {
            Environment.SetEnvironmentVariable(name, null);
        }
    }

    [Fact]
    public void GetEnvironmentVariable_NameOnTheAllowlist_ReturnsTheValue()
    {
        const string name = "LARI_TEST_ALLOWLISTED_VALUE";
        Environment.SetEnvironmentVariable(name, "visible-value");
        try
        {
            var tools = new SystemTools([name]);

            Assert.Equal("visible-value", tools.GetEnvironmentVariable(name));
        }
        finally
        {
            Environment.SetEnvironmentVariable(name, null);
        }
    }

    [Fact]
    public void DefaultAllowlist_DoesNotContainSecretBearingNames()
    {
        foreach (var name in SystemTools.DefaultEnvironmentVariableAllowlist)
        {
            Assert.DoesNotContain("KEY", name, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("SECRET", name, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("PASSWORD", name, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("TOKEN", name, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("CONNECTION", name, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("DATABASE", name, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void GetRandomNumber_ValidRange_ReturnsNumberWithinRange()
    {
        var resultStr = _tools.GetRandomNumber(10, 20);
        int result = int.Parse(resultStr);
        Assert.True(result >= 10 && result < 20);
    }

    [Fact]
    public void GenerateGuid_ReturnsValidGuid()
    {
        var resultStr = _tools.GenerateGuid();
        Assert.True(Guid.TryParse(resultStr, out _));
    }
}
