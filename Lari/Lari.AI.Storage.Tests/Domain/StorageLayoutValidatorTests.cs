using Lari.AI.Storage.Domain;
using Xunit;

namespace Lari.AI.Storage.Tests.Domain;

public sealed class StorageLayoutValidatorTests
{
    private const string Setting = "Modules:storage:local:BasePath";

    [Theory]
    [InlineData("../x")]
    [InlineData("/x")]
    [InlineData("a//b")]
    [InlineData("a/./b")]
    [InlineData("a/../b")]
    [InlineData("a/b.")]
    [InlineData("a\\b")]
    [InlineData("a b")]
    [InlineData("a:b")]
    [InlineData("é")]
    public void InvalidBasePath_FailsNamingTheSetting(string value)
    {
        var ex = Assert.Throws<ArgumentException>(() => StorageLayoutValidator.NormalizeBasePath(value, Setting));

        Assert.Contains(Setting, ex.Message);
    }

    [Fact]
    public void TooLongBasePath_Fails()
    {
        var ex = Assert.Throws<ArgumentException>(() => StorageLayoutValidator.NormalizeBasePath(new string('a', 300), Setting));

        Assert.Contains(Setting, ex.Message);
    }

    [Theory]
    [InlineData("lari/prod/", "lari/prod")]
    [InlineData("lari/prod", "lari/prod")]
    [InlineData("a.b_c-d/e", "a.b_c-d/e")]
    [InlineData("", "")]
    [InlineData(null, "")]
    [InlineData("   ", "")]
    public void ValidBasePath_IsNormalized(string? value, string expected)
        => Assert.Equal(expected, StorageLayoutValidator.NormalizeBasePath(value, Setting));

    [Fact]
    public void BasePathOfExactlyTwoHundredCharacters_Passes()
        => Assert.Equal(200, StorageLayoutValidator.NormalizeBasePath(new string('a', 200), Setting).Length);

    [Theory]
    [InlineData("maybe")]
    [InlineData("1")]
    public void InvalidTenantPrefix_FailsNamingTheSetting(string value)
    {
        var ex = Assert.Throws<ArgumentException>(() => Support.TestLayout.Options(("Modules:storage:TenantPrefix", value)));

        Assert.Contains("Modules:storage:TenantPrefix", ex.Message);
    }

    [Theory]
    [InlineData("auto")]
    [InlineData("true")]
    [InlineData("false")]
    [InlineData("TRUE")]
    public void ValidTenantPrefix_Parses(string value)
        => Support.TestLayout.Options(("Modules:storage:TenantPrefix", value));

    [Theory]
    [InlineData("storage-local", "local")]
    [InlineData("aws-s3", "aws-s3")]
    [InlineData("azure-blob", "azure-blob")]
    [InlineData("gcp-gcs", "gcp-gcs")]
    public void ConfigurationKey_IsTheProviderNameWithoutTheStoragePrefix(string provider, string key)
        => Assert.Equal(key, Lari.AI.Storage.Configuration.StorageLayoutOptions.ConfigurationKeyFor(provider));

    [Fact]
    public void BasePath_FallsBackToTheEnvironmentKey()
    {
        var options = Support.TestLayout.Options(("STORAGE_AWS_S3_BASE_PATH", "lari/env"));

        Assert.Equal("lari/env", options.GetProvider("aws-s3").BasePath);
        Assert.Equal(string.Empty, options.GetProvider("storage-local").BasePath);
    }
}
