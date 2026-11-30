using Lari.AI.Core.Secrets.Domain;
using Xunit;

namespace Lari.AI.Core.Tests.Secrets.Domain;

public class PlaintextSecretDetectorTests
{
    [Theory]
    [InlineData("Bearer sk-abcdefghijklmnopqrstuvwxyz123456")]
    [InlineData("AKIAABCDEFGHIJKLMNOP")]
    [InlineData("AIzaSyEXAMPLE-NOT-A-REAL-KEY-0000000000")]
    [InlineData("ghp_abcdefghijklmnopqrstuvwxyz1234567890")]
    [InlineData("xoxb-1234567890-abcdefghij")]
    [InlineData("eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxMjM0NTY3ODkwIn0.dozjgNryP4J3jVmNHl0w5N_XgL0n3I9PlFUP0THsR8U")]
    public void Detect_RecognizesKnownSecretFormats(string value)
    {
        Assert.NotNull(PlaintextSecretDetector.Detect(value));
    }

    [Theory]
    [InlineData("${{secret:my-api-key}}")]
    [InlineData("Bearer ${{secret:my-api-key}}")]
    [InlineData("plain descriptive text")]
    [InlineData(null)]
    [InlineData("")]
    public void Detect_IgnoresPlaceholdersAndOrdinaryText(string? value)
    {
        Assert.Null(PlaintextSecretDetector.Detect(value));
    }

    [Fact]
    public void EnsureNoPlaintextSecrets_ThrowsWithFieldNameInMessage()
    {
        var exception = Assert.Throws<ArgumentException>(() =>
            PlaintextSecretDetector.EnsureNoPlaintextSecrets(
            [
                ("headers.Authorization", "Bearer sk-abcdefghijklmnopqrstuvwxyz123456")
            ]));

        Assert.Contains("headers.Authorization", exception.Message);
    }

    [Fact]
    public void EnsureNoPlaintextSecrets_DoesNotThrowForPlaceholderReferences()
    {
        PlaintextSecretDetector.EnsureNoPlaintextSecrets(
        [
            ("headers.Authorization", "Bearer ${{secret:my-api-key}}"),
            ("bodyTemplate", null)
        ]);
    }
}
