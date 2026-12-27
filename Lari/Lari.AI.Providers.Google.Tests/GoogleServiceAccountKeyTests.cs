using System.Security.Cryptography;
using System.Text.Json;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Providers.Google.Media;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Providers.Google.Tests;

public sealed class GoogleServiceAccountKeyTests
{
    private sealed class Clients : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }

    private static string KeyFile(string type)
    {
        using var rsa = RSA.Create(2048);
        return JsonSerializer.Serialize(new { type, client_email = "media@example.iam.gserviceaccount.com", private_key = rsa.ExportPkcs8PrivateKeyPem() });
    }

    private static Dictionary<string, string> Config(string key) => new() { ["ProjectId"] = "p", ["ServiceAccountKey"] = key };

    [Fact]
    public void ATenantKey_NeedsNoHostCredential()
        => Assert.NotNull(new GoogleVeoGenerationClientFactory(new Clients()).CreateClient("google-media", Config(KeyFile("service_account"))));

    [Theory]
    [InlineData("external_account")]
    [InlineData("authorized_user")]
    public void AnotherCredentialType_IsRefused(string type)
        => Assert.Throws<LariException>(() => new GoogleImagenGenerationClientFactory(new Clients()).CreateClient("google-media", Config(KeyFile(type))));

    [Fact]
    public void TheRefusalNeverQuotesTheValue()
    {
        var error = Assert.Throws<LariException>(
            () => new GoogleVeoGenerationClientFactory(new Clients()).CreateClient("google-media", Config("not-json-SENTINEL")));

        Assert.DoesNotContain("SENTINEL", error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void TheKeyIsDeclaredSecret()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddGoogleMediaGeneration();
        var descriptor = services.BuildServiceProvider().GetServices<ModuleDescriptor>().Single(module => module.Name == "google-media");

        Assert.True(descriptor.Parameters.Single(parameter => parameter.Name == "ServiceAccountKey").IsSecret);
    }
}
