using Lari.AI.Api.DependencyInjection;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace Lari.AI.Api.Tests;

/// <summary>
/// The key ring decision of the host: in memory by default (the framework would otherwise write an unencrypted key under the home
/// directory and warn on every start, as the container showed), persisted only when <c>Lari:DataProtection:KeysPath</c> is set.
/// The "No XML encryptor configured" warning only appears on Linux, where the operating system does not encrypt the keys; on a
/// Linux container the check was made by hand (no key file written, no warning), and these tests pin the configuration that
/// produces it.
/// </summary>
public sealed class CoreApiDataProtectionTests
{
    [Fact]
    public async Task TheRunningHost_UsesTheInMemoryKeyRing_AndSilencesTheKeyManagersUnencryptedKeyWarning()
    {
        await using var factory = new CoreApiFactory();
        using var client = factory.CreateClient();

        Assert.IsType<ApiDataProtection.InMemoryXmlRepository>(factory.Services.GetRequiredService<IOptions<KeyManagementOptions>>().Value.XmlRepository);
        Assert.Equal(
            "Error",
            factory.Services.GetRequiredService<IConfiguration>()["Logging:LogLevel:Microsoft.AspNetCore.DataProtection.KeyManagement.XmlKeyManager"]);
        var protector = factory.Services.GetRequiredService<IDataProtectionProvider>().CreateProtector("test");
        Assert.Equal("x", protector.Unprotect(protector.Protect("x")));
    }
}
