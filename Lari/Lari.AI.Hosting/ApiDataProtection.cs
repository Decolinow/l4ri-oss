using Lari.AI.Runtime.Secrets.Infrastructure;
using Microsoft.Extensions.Configuration;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using Microsoft.AspNetCore.DataProtection.XmlEncryption;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.Extensions.DependencyInjection;

namespace Lari.AI.Hosting;

/// <summary>
/// Decides where the ASP.NET Core data-protection key ring lives. The host uses data protection only for the short-lived
/// (10 minute) external sign-in cookie and the OAuth state and correlation cookies of "Sign in with Google/GitHub"; module secrets
/// and stored credentials are encrypted with <c>LARI_ENCRYPTION_KEY</c>, not with these keys, and bearer tokens are not protected
/// by them. A key ring that is lost on restart therefore costs nothing but a sign-in that was in flight.
/// <list type="bullet">
/// <item><b>Default (no setting): an in-memory key ring.</b> The framework creates its key at start (a hosted service initializes
/// the ring), and by default writes it, unencrypted, under the home directory, with the warning "No XML encryptor configured" on
/// every start. Here the key never leaves the process: nothing is written, so the container needs no writable home and every
/// replica has its own keys. (The key manager itself, not <c>UseEphemeralDataProtectionProvider</c>, is pointed at memory: the
/// ephemeral provider only replaces the provider that callers resolve, the hosted service still writes a key to disk.)</item>
/// <item><b><c>Lari:DataProtection:KeysPath</c>: a persisted key ring</b> in that directory (a volume shared by all replicas),
/// needed when external sign-in must survive a restart or run on several replicas behind a load balancer without session affinity.
/// When <c>LARI_ENCRYPTION_KEY</c> is set the keys are encrypted at rest with AES-256-GCM under a key derived from it (HKDF-SHA256);
/// <c>LARI_ENCRYPTION_PREVIOUS_KEYS</c> lists retired secrets that still decrypt the ring, so rotating the key does not lose it (the ring is
/// rewritten under the current key only when the framework creates the next key); without it they are stored unencrypted and the host logs a warning at start, so the directory must then be as protected as the other
/// secrets of the installation. Keys written before the secret was configured are still read; new keys are written encrypted.</item>
/// </list>
/// The application name isolates this host's protected payloads from any other application that shares the key directory. The
/// framework's own warning about an unencrypted key ring is silenced in <c>appsettings.json</c> (<c>Logging:LogLevel</c> of the key manager):
/// in memory there is nothing at rest, and with a <c>KeysPath</c> this host logs its own warning when no encryption key is configured.
/// </summary>
public static class ApiDataProtection
{
    /// <summary>The application name the reference host isolates its protected payloads under, and the default of <see cref="AddLariApiDataProtection"/>.</summary>
    public const string ApplicationName = "Lari.AI.Api";

    /// <summary>
    /// Registers data protection as described on this class. <paramref name="applicationName"/> isolates the protected payloads of the
    /// host from any other application that shares the key directory; a host that wants its own isolation passes its own name.
    /// </summary>
    public static IServiceCollection AddLariApiDataProtection(IServiceCollection services, IConfiguration configuration, string applicationName = ApplicationName)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentException.ThrowIfNullOrWhiteSpace(applicationName);
        var builder = services.AddDataProtection().SetApplicationName(applicationName);
        var keysPath = configuration["Lari:DataProtection:KeysPath"];
        if (string.IsNullOrWhiteSpace(keysPath))
        {
            services.Configure<KeyManagementOptions>(options => options.XmlRepository = new InMemoryXmlRepository());
            return services;
        }

        if (keysPath.Contains('\0'))
        {
            throw new InvalidOperationException("Lari:DataProtection:KeysPath is not a valid directory path.");
        }

        builder.PersistKeysToFileSystem(Directory.CreateDirectory(keysPath.Trim()));
        var secret = configuration[SecretConfigurationKey];
        if (string.IsNullOrWhiteSpace(secret))
        {
            services.AddSingleton<IHostedService>(provider => new UnencryptedKeyRingWarning(
                provider.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(ApiDataProtection).FullName!),
                keysPath.Trim()));
            return services;
        }

        var cipher = KeyRingCipher.FromSecrets(secret, AesEncryptionService.ReadPreviousKeys(configuration));
        services.Configure<KeyManagementOptions>(options => options.XmlEncryptor = new KeyRingEncryptor(cipher));
        // The framework recreates the decryptor named in each stored key from the service provider.
        services.AddSingleton(cipher);
        return services;
    }

    /// <summary>The configuration key of the host's secret-encryption key, the source of the key-ring key.</summary>
    public const string SecretConfigurationKey = "LARI_ENCRYPTION_KEY";

    private sealed class UnencryptedKeyRingWarning(ILogger logger, string keysPath) : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken)
        {
            logger.LogWarning(
                "The data-protection key ring in {KeysPath} is stored unencrypted because {Key} is not set. Set it to encrypt the keys at rest, or keep that directory as protected as the other secrets of the installation.",
                keysPath,
                SecretConfigurationKey);
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    /// <summary>AES-256-GCM under a key derived (HKDF-SHA256) from the host's encryption secret.</summary>
    internal sealed class KeyRingCipher
    {
        private const int NonceSize = 12;
        private const int TagSize = 16;
        private static readonly byte[] Info = Encoding.UTF8.GetBytes("lari.data-protection.key-ring.v1");
        private readonly byte[] _key;
        private readonly byte[][] _previousKeys;

        private KeyRingCipher(byte[] key, byte[][] previousKeys)
        {
            _key = key;
            _previousKeys = previousKeys;
        }

        public static KeyRingCipher FromSecret(string secret) => FromSecrets(secret, []);

        /// <summary>The current secret encrypts; the previous ones (retired, most recent first as configured) are only tried to decrypt.</summary>
        public static KeyRingCipher FromSecrets(string secret, IEnumerable<string> previousSecrets)
            => new(Derive(secret), previousSecrets.Where(value => !string.IsNullOrWhiteSpace(value)).Select(Derive).ToArray());

        private static byte[] Derive(string secret)
            => HKDF.DeriveKey(HashAlgorithmName.SHA256, Encoding.UTF8.GetBytes(secret), 32, salt: null, info: Info);

        public byte[] Encrypt(byte[] plaintext)
        {
            var nonce = RandomNumberGenerator.GetBytes(NonceSize);
            var cipher = new byte[plaintext.Length];
            var tag = new byte[TagSize];
            using var aes = new AesGcm(_key, TagSize);
            aes.Encrypt(nonce, plaintext, cipher, tag, Info);
            return [.. nonce, .. tag, .. cipher];
        }

        public byte[] Decrypt(byte[] payload)
        {
            if (payload.Length < NonceSize + TagSize)
            {
                throw new CryptographicException("The encrypted data-protection key is truncated.");
            }

            CryptographicException? first = null;
            foreach (var key in _previousKeys.Prepend(_key))
            {
                try
                {
                    return Decrypt(payload, key);
                }
                catch (CryptographicException exception)
                {
                    first ??= exception;
                }
            }

            throw first!;
        }

        private static byte[] Decrypt(byte[] payload, byte[] key)
        {
            var nonce = payload.AsSpan(0, NonceSize);
            var tag = payload.AsSpan(NonceSize, TagSize);
            var cipher = payload.AsSpan(NonceSize + TagSize);
            var plaintext = new byte[cipher.Length];
            using var aes = new AesGcm(key, TagSize);
            aes.Decrypt(nonce, cipher, tag, plaintext, Info);
            return plaintext;
        }
    }

    internal sealed class KeyRingEncryptor(KeyRingCipher cipher) : IXmlEncryptor
    {
        public EncryptedXmlInfo Encrypt(XElement plaintextElement)
        {
            ArgumentNullException.ThrowIfNull(plaintextElement);
            var payload = cipher.Encrypt(Encoding.UTF8.GetBytes(plaintextElement.ToString(SaveOptions.DisableFormatting)));
            var element = new XElement("encryptedKey", new XElement("value", Convert.ToBase64String(payload)));
            return new EncryptedXmlInfo(element, typeof(KeyRingDecryptor));
        }
    }

    /// <summary>The framework instantiates the decryptor type named in each stored key (from the container); it takes the cipher from there.</summary>
    internal sealed class KeyRingDecryptor : IXmlDecryptor
    {
        private readonly KeyRingCipher _cipher;

        internal KeyRingDecryptor(KeyRingCipher cipher) => _cipher = cipher;

        public KeyRingDecryptor(IServiceProvider services)
            : this(services.GetService(typeof(KeyRingCipher)) as KeyRingCipher
                ?? throw new InvalidOperationException($"The data-protection key ring is encrypted but {SecretConfigurationKey} is not set: set the same value that encrypted it."))
        {
        }

        public XElement Decrypt(XElement encryptedElement)
        {
            ArgumentNullException.ThrowIfNull(encryptedElement);
            var value = encryptedElement.Element("value")?.Value
                ?? throw new CryptographicException("The encrypted data-protection key has no value.");
            var plaintext = _cipher.Decrypt(Convert.FromBase64String(value));
            return XElement.Parse(Encoding.UTF8.GetString(plaintext));
        }
    }

    /// <summary>Keeps the key ring in memory: gone with the process, never on disk.</summary>
    internal sealed class InMemoryXmlRepository : IXmlRepository
    {
        private readonly object _gate = new();
        private readonly List<XElement> _elements = [];

        public IReadOnlyCollection<XElement> GetAllElements()
        {
            lock (_gate)
            {
                return _elements.ToArray();
            }
        }

        public void StoreElement(XElement element, string friendlyName)
        {
            lock (_gate)
            {
                _elements.Add(element);
            }
        }
    }
}
