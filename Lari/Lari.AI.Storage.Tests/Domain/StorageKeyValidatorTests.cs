using Lari.AI.Storage.Domain;
using Xunit;

namespace Lari.AI.Storage.Tests.Domain;

public sealed class StorageKeyValidatorTests
{
    [Theory]
    [InlineData("a/b/c.txt")]
    [InlineData("contract/1234/obj.bin")]
    [InlineData("folder/name.txt")]
    [InlineData("na..me.bin")]
    [InlineData("..hidden-leading-dots.bin")]
    [InlineData("single-file.bin")]
    public void Validate_AcceptsSafeRelativeKeys(string key)
    {
        var normalized = StorageKeyValidator.Validate(key);

        Assert.Equal(key, normalized);
    }

    [Fact]
    public void Validate_NormalizesBackslashesToForwardSlashes()
    {
        var normalized = StorageKeyValidator.Validate("folder\\name\\file.bin");

        Assert.Equal("folder/name/file.bin", normalized);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Validate_RejectsNullOrBlank(string? key)
    {
        Assert.ThrowsAny<ArgumentException>(() => StorageKeyValidator.Validate(key!));
    }

    [Theory]
    [InlineData("/absolute/path.bin")]
    [InlineData("\\absolute\\path.bin")]
    [InlineData("C:\\absolute\\path.bin")]
    [InlineData("C:/absolute/path.bin")]
    [InlineData("C:relative/path.bin")]
    public void Validate_RejectsRootedKeys(string key)
    {
        Assert.Throws<ArgumentException>(() => StorageKeyValidator.Validate(key));
    }

    [Theory]
    [InlineData("../escape.bin")]
    [InlineData("folder/../escape.bin")]
    [InlineData("folder/./same.bin")]
    [InlineData("./leading-dot.bin")]
    [InlineData("a\\..\\b.bin")]
    [InlineData("..")]
    [InlineData(".")]
    public void Validate_RejectsDotOrTraversalSegments(string key)
    {
        Assert.Throws<ArgumentException>(() => StorageKeyValidator.Validate(key));
    }

    [Fact]
    public void Validate_RejectsKeyMadeOnlyOfSeparators()
    {
        Assert.Throws<ArgumentException>(() => StorageKeyValidator.Validate("///"));
    }
}
