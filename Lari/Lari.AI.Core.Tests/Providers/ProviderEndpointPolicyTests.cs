using Lari.AI.Core.Providers.Domain;
using Xunit;

namespace Lari.AI.Core.Tests.Providers;

public sealed class ProviderEndpointPolicyTests
{
    private static readonly IReadOnlyList<string> Hosts = ["elevenlabs.io"];

    [Theory]
    [InlineData("https://elevenlabs.io")]
    [InlineData("https://api.elevenlabs.io")]
    [InlineData("https://api.us.elevenlabs.io/v1")]
    [InlineData("HTTPS://API.ELEVENLABS.IO")]
    [InlineData("https://api.elevenlabs.io.")]
    public void Validate_AcceptsAnHttpsUrlOnAListedHostOrSubdomain(string url)
        => Assert.NotNull(ProviderEndpointPolicy.Validate(url, Hosts, "Test"));

    [Theory]
    [InlineData("http://api.elevenlabs.io")]
    [InlineData("ftp://api.elevenlabs.io")]
    [InlineData("/relative")]
    [InlineData("api.elevenlabs.io")]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("https://user:pw@api.elevenlabs.io")]
    [InlineData("https://user@api.elevenlabs.io")]
    [InlineData("https://api.elevenlabs.io?x=1")]
    [InlineData("https://api.elevenlabs.io/v1#frag")]
    public void Validate_RejectsAUrlThatIsNotAnHttpsUrlWithoutCredentialsQueryOrFragment(string? url)
        => Assert.Throws<ArgumentException>(() => ProviderEndpointPolicy.Validate(url, Hosts, "Test"));

    [Theory]
    [InlineData("https://evilelevenlabs.io")]
    [InlineData("https://elevenlabs.io.evil.example")]
    [InlineData("https://evil.example")]
    [InlineData("https://io")]
    public void Validate_RejectsAHostOutsideTheList_IncludingSuffixLookAlikes(string url)
    {
        var exception = Assert.Throws<ArgumentException>(() => ProviderEndpointPolicy.Validate(url, Hosts, "Test"));

        Assert.Contains("Test", exception.Message);
    }

    [Theory]
    [InlineData("https://10.1.2.3/v1")]
    [InlineData("https://127.0.0.1")]
    [InlineData("https://[::1]/v1")]
    [InlineData("https://localhost")]
    [InlineData("https://tts.localhost")]
    public void Validate_RejectsIpLiteralsAndLocalhostUnlessListedExactly(string url)
    {
        Assert.Throws<ArgumentException>(() => ProviderEndpointPolicy.Validate(url, Hosts, "Test"));
        Assert.Throws<ArgumentException>(() => ProviderEndpointPolicy.Validate(url, ["3", "1.2.3", "1", "com"], "Test"));
    }

    [Theory]
    [InlineData("https://10.1.2.3/v1", "10.1.2.3")]
    [InlineData("https://127.0.0.1", "127.0.0.1")]
    [InlineData("https://[::1]/v1", "[::1]")]
    [InlineData("https://localhost:8443", "localhost")]
    [InlineData("https://tts.localhost", "tts.localhost")]
    public void Validate_AcceptsAnIpLiteralOrLocalhostByExactEntry(string url, string entry)
        => Assert.NotNull(ProviderEndpointPolicy.Validate(url, [entry], "Test"));

    [Fact]
    public void Validate_NormalizesAnInternationalizedHostBeforeTheMatch()
    {
        var uri = ProviderEndpointPolicy.Validate("https://api.bücher.example", ["xn--bcher-kva.example"], "Test");

        Assert.Equal("api.xn--bcher-kva.example", uri.IdnHost);
        Assert.Throws<ArgumentException>(() => ProviderEndpointPolicy.Validate("https://api.bücher.example", Hosts, "Test"));
    }

    [Fact]
    public void Validate_IgnoresATrailingDotAndLeadingDotOnListEntries()
        => Assert.NotNull(ProviderEndpointPolicy.Validate("https://api.elevenlabs.io", [".elevenlabs.io."], "Test"));

    [Fact]
    public void Validate_WithAnEmptyList_RejectsEveryHost()
        => Assert.Throws<ArgumentException>(() => ProviderEndpointPolicy.Validate("https://api.elevenlabs.io", [], "Test"));

    [Fact]
    public void Validate_NeverEchoesUserInfoInTheMessage()
    {
        var exception = Assert.Throws<ArgumentException>(
            () => ProviderEndpointPolicy.Validate("https://user:s3cret@evil.example", Hosts, "Test"));

        Assert.DoesNotContain("s3cret", exception.Message);
    }

    [Fact]
    public void ReadOperatorHosts_ReturnsTheDefaultsWhenNothingIsConfigured()
        => Assert.Equal(Hosts, ProviderEndpointPolicy.ReadOperatorHosts(null, null, Hosts));

    [Fact]
    public void ReadOperatorHosts_CombinesTheCommaSeparatedValueAndTheIndexedChildren()
        => Assert.Equal(
            ["a.example", "b.example", "c.example"],
            ProviderEndpointPolicy.ReadOperatorHosts("a.example, b.example", ["c.example", " "], Hosts));

    [Theory]
    [InlineData("us-central1-aiplatform.googleapis.com")]
    [InlineData("us-central1-aiplatform.googleapis.com:443")]
    [InlineData("https://europe-west4-aiplatform.googleapis.com")]
    [InlineData("https://aiplatform.googleapis.com/v1/projects/p")]
    [InlineData("API.GoogleAPIs.com.")]
    public void ValidateEndpointHost_NormalizesSchemePortAndPathBeforeTheMatch(string endpoint)
        => Assert.EndsWith("googleapis.com", ProviderEndpointPolicy.ValidateEndpointHost(endpoint, ["googleapis.com"], "Test"));

    [Theory]
    [InlineData("evil.example:443")]
    [InlineData("evilgoogleapis.com")]
    [InlineData("googleapis.com.evil.example")]
    [InlineData("http://us-central1-aiplatform.googleapis.com")]
    [InlineData("https://user:pw@aiplatform.googleapis.com")]
    [InlineData("user@aiplatform.googleapis.com")]
    [InlineData("169.254.169.254")]
    [InlineData("http://169.254.169.254")]
    [InlineData("127.0.0.1:8080")]
    [InlineData("localhost:8080")]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("  ")]
    public void ValidateEndpointHost_RejectsAnEndpointOutsideTheListOrWithoutHttps(string? endpoint)
        => Assert.Throws<ArgumentException>(() => ProviderEndpointPolicy.ValidateEndpointHost(endpoint, ["googleapis.com"], "Test"));

    [Theory]
    [InlineData("169.254.169.254", "169.254.169.254")]
    [InlineData("localhost:8080", "localhost")]
    [InlineData("https://vpce-0123.bedrock-runtime.us-east-1.vpce.amazonaws.com", "amazonaws.com")]
    public void ValidateEndpointHost_AcceptsAnIpLiteralOrLocalhostOnlyByExactEntry(string endpoint, string entry)
        => Assert.NotNull(ProviderEndpointPolicy.ValidateEndpointHost(endpoint, [entry], "Test"));

    [Fact]
    public void ValidateEndpointHost_NeverEchoesUserInfoInTheMessage()
    {
        var exception = Assert.Throws<ArgumentException>(
            () => ProviderEndpointPolicy.ValidateEndpointHost("https://user:s3cret@evil.example", ["googleapis.com"], "Test"));

        Assert.DoesNotContain("s3cret", exception.Message);
    }
}
