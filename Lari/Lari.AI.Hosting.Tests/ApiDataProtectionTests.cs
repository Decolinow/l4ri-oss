using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace Lari.AI.Hosting.Tests;

/// <summary>
/// The key ring decision of a host: in memory by default (the framework would otherwise write an unencrypted key under the home
/// directory and warn on every start), persisted only when <c>Lari:DataProtection:KeysPath</c> is set.
/// </summary>
public sealed class ApiDataProtectionTests
{
    [Fact]
    public void ByDefault_TheKeyRingIsInMemory_AndStillProtects()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        ApiDataProtection.AddLariApiDataProtection(services, new ConfigurationBuilder().Build());
        using var provider = services.BuildServiceProvider();

        var protector = provider.GetRequiredService<IDataProtectionProvider>().CreateProtector("test");
        var payload = protector.Protect("external sign-in state");

        Assert.Equal("external sign-in state", protector.Unprotect(payload));
        Assert.IsType<ApiDataProtection.InMemoryXmlRepository>(provider.GetRequiredService<IOptions<KeyManagementOptions>>().Value.XmlRepository);
        Assert.Equal("Lari.AI.Api", provider.GetRequiredService<IOptions<DataProtectionOptions>>().Value.ApplicationDiscriminator);
    }

    [Fact]
    public void WithAKeysPath_TheKeysArePersistedAndASecondHostReadsThem()
    {
        var directory = Path.Combine(Path.GetTempPath(), "l4ri-dp-" + Guid.NewGuid().ToString("N"));
        try
        {
            var settings = new ConfigurationBuilder().AddInMemoryCollection([new("Lari:DataProtection:KeysPath", directory)]).Build();

            string payload;
            using (var first = Build(settings))
            {
                payload = first.GetRequiredService<IDataProtectionProvider>().CreateProtector("test").Protect("shared");
            }

            Assert.NotEmpty(Directory.GetFiles(directory, "key-*.xml"));
            using var second = Build(settings);
            Assert.Equal("shared", second.GetRequiredService<IDataProtectionProvider>().CreateProtector("test").Unprotect(payload));
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }

        static ServiceProvider Build(IConfiguration configuration)
        {
            var services = new ServiceCollection();
            services.AddLogging();
            ApiDataProtection.AddLariApiDataProtection(services, configuration);
            return services.BuildServiceProvider();
        }
    }

    [Fact]
    public void AHostCanNameItsOwnApplication()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        ApiDataProtection.AddLariApiDataProtection(services, new ConfigurationBuilder().Build(), "Another.Host");
        using var provider = services.BuildServiceProvider();

        Assert.Equal("Another.Host", provider.GetRequiredService<IOptions<DataProtectionOptions>>().Value.ApplicationDiscriminator);
    }

    // ---- the key ring at rest (security review L8) ----

    private const string Secret = "a-test-encryption-key-of-enough-length-0123456789";

    private static ServiceProvider BuildWith(string directory, string? secret, string? previousKeys = null)
    {
        var values = new List<KeyValuePair<string, string?>> { new("Lari:DataProtection:KeysPath", directory) };
        if (previousKeys is not null)
        {
            values.Add(new("LARI_ENCRYPTION_PREVIOUS_KEYS", previousKeys));
        }

        if (secret is not null)
        {
            values.Add(new("LARI_ENCRYPTION_KEY", secret));
        }

        var services = new ServiceCollection();
        services.AddLogging();
        ApiDataProtection.AddLariApiDataProtection(services, new ConfigurationBuilder().AddInMemoryCollection(values).Build());
        return services.BuildServiceProvider();
    }

    [Fact]
    public void WithAnEncryptionKey_TheKeysOnDiskAreEncryptedAndStillRoundTrip()
    {
        var directory = Path.Combine(Path.GetTempPath(), "l4ri-dp-" + Guid.NewGuid().ToString("N"));
        try
        {
            string payload;
            using (var first = BuildWith(directory, Secret))
            {
                payload = first.GetRequiredService<IDataProtectionProvider>().CreateProtector("test").Protect("shared");
            }

            var file = Assert.Single(Directory.GetFiles(directory, "key-*.xml"));
            var xml = File.ReadAllText(file);
            Assert.DoesNotContain("<masterKey", xml, StringComparison.Ordinal);
            Assert.Contains("encryptedKey", xml, StringComparison.Ordinal);

            using var second = BuildWith(directory, Secret);
            Assert.Equal("shared", second.GetRequiredService<IDataProtectionProvider>().CreateProtector("test").Unprotect(payload));
        }
        finally
        {
            DeleteQuietly(directory);
        }
    }

    [Fact]
    public void AnEncryptedKeyRingIsNotReadableWithAnotherKey()
    {
        var directory = Path.Combine(Path.GetTempPath(), "l4ri-dp-" + Guid.NewGuid().ToString("N"));
        try
        {
            string payload;
            using (var first = BuildWith(directory, Secret))
            {
                payload = first.GetRequiredService<IDataProtectionProvider>().CreateProtector("test").Protect("shared");
            }

            using var other = BuildWith(directory, "another-encryption-key-of-enough-length-9876543210");
            Assert.ThrowsAny<Exception>(() => other.GetRequiredService<IDataProtectionProvider>().CreateProtector("test").Unprotect(payload));
        }
        finally
        {
            DeleteQuietly(directory);
        }
    }

    [Fact]
    public void WithoutAnEncryptionKey_TheKeysStayPlainAndAWarningIsLoggedAtStart()
    {
        var directory = Path.Combine(Path.GetTempPath(), "l4ri-dp-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var provider = BuildWith(directory, secret: null);
            provider.GetRequiredService<IDataProtectionProvider>().CreateProtector("test").Protect("x");

            Assert.Contains("<masterKey", File.ReadAllText(Assert.Single(Directory.GetFiles(directory, "key-*.xml"))), StringComparison.Ordinal);
            Assert.Contains(provider.GetServices<Microsoft.Extensions.Hosting.IHostedService>(), service => service.GetType().Name == "UnencryptedKeyRingWarning");
        }
        finally
        {
            DeleteQuietly(directory);
        }
    }

    [Fact]
    public void KeysWrittenBeforeTheKeyWasConfiguredAreStillRead()
    {
        var directory = Path.Combine(Path.GetTempPath(), "l4ri-dp-" + Guid.NewGuid().ToString("N"));
        try
        {
            string payload;
            using (var plain = BuildWith(directory, secret: null))
            {
                payload = plain.GetRequiredService<IDataProtectionProvider>().CreateProtector("test").Protect("old");
            }

            using var encrypted = BuildWith(directory, Secret);
            Assert.Equal("old", encrypted.GetRequiredService<IDataProtectionProvider>().CreateProtector("test").Unprotect(payload));
        }
        finally
        {
            DeleteQuietly(directory);
        }
    }

    [Fact]
    public void AfterTheKeyRotatesTheRingStaysReadableOnlyWhileTheRetiredKeyIsListed()
    {
        var directory = Path.Combine(Path.GetTempPath(), "l4ri-dp-" + Guid.NewGuid().ToString("N"));
        const string rotated = "the-rotated-encryption-key-of-enough-length-5555";
        try
        {
            string payload;
            using (var first = BuildWith(directory, Secret))
            {
                payload = first.GetRequiredService<IDataProtectionProvider>().CreateProtector("test").Protect("in flight");
            }

            using (var withPrevious = BuildWith(directory, rotated, previousKeys: $" {Secret} ,"))
            {
                Assert.Equal("in flight", withPrevious.GetRequiredService<IDataProtectionProvider>().CreateProtector("test").Unprotect(payload));
            }

            using var withoutPrevious = BuildWith(directory, rotated);
            Assert.ThrowsAny<Exception>(() => withoutPrevious.GetRequiredService<IDataProtectionProvider>().CreateProtector("test").Unprotect(payload));
        }
        finally
        {
            DeleteQuietly(directory);
        }
    }

    private static void DeleteQuietly(string directory)
    {
        if (Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
