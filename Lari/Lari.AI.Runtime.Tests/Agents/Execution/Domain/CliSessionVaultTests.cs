using System.IO.Compression;
using System.Security.Cryptography;
using Lari.AI.Runtime.Agents.Execution.Cli;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

public sealed class CliSessionVaultTests : IDisposable
{
    private const int LargeFileBytes = 24 * 1024 * 1024;
    private const long AllocationBound = 8 * 1024 * 1024;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "lari-vault-" + Guid.NewGuid().ToString("N"));
    private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
    private readonly Guid _id = Guid.NewGuid();
    private readonly string _session;

    public CliSessionVaultTests()
    {
        _session = Path.Combine(_root, _id.ToString("N"));
        Directory.CreateDirectory(_session);
    }

    public void Dispose() { try { Directory.Delete(_root, true); } catch (IOException) { } }

    private CliSessionVault Vault() => new(_key);

    private byte[] WriteFile(string name, int length)
    {
        var bytes = RandomNumberGenerator.GetBytes(length);
        File.WriteAllBytes(Path.Combine(_session, name), bytes);
        return bytes;
    }

    [Fact]
    public void SealingAndUnsealingALargeSessionKeepsMemoryBounded()
    {
        var content = WriteFile("transcript.bin", LargeFileBytes);

        var before = GC.GetAllocatedBytesForCurrentThread();
        Vault().Seal(_session, _id);
        var sealing = GC.GetAllocatedBytesForCurrentThread() - before;

        before = GC.GetAllocatedBytesForCurrentThread();
        Assert.True(Vault().TryUnseal(_session, _id));
        var unsealing = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.True(sealing < AllocationBound, $"Seal allocated {sealing} bytes.");
        Assert.True(unsealing < AllocationBound, $"TryUnseal allocated {unsealing} bytes.");
        Assert.Equal(content, File.ReadAllBytes(Path.Combine(_session, "transcript.bin")));
    }

    [Fact]
    public void ASessionOfSeveralFilesSurvivesTheRoundTripAndLeavesOnlyTheSealedFile()
    {
        var first = WriteFile("a.bin", 200_000);
        Directory.CreateDirectory(Path.Combine(_session, "home"));
        var second = WriteFile(Path.Combine("home", "b.bin"), 3);

        Vault().Seal(_session, _id);
        Assert.Equal(CliSessionVault.SealedPath(_session), Assert.Single(Directory.EnumerateFileSystemEntries(_root)));

        Assert.True(Vault().TryUnseal(_session, _id));
        Assert.Equal(first, File.ReadAllBytes(Path.Combine(_session, "a.bin")));
        Assert.Equal(second, File.ReadAllBytes(Path.Combine(_session, "home", "b.bin")));
        Assert.False(File.Exists(CliSessionVault.SealedPath(_session)));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(100)]
    [InlineData(70_000)]
    public void ATruncatedSealedSessionIsRefused(int cut)
    {
        WriteFile("a.bin", 200_000);
        Vault().Seal(_session, _id);
        var path = CliSessionVault.SealedPath(_session);
        var bytes = File.ReadAllBytes(path);
        File.WriteAllBytes(path, bytes[..^cut]);

        Assert.False(Vault().TryUnseal(_session, _id));
        Assert.False(Directory.Exists(_session));
        Assert.False(File.Exists(path));
    }

    [Theory]
    [InlineData(40)]
    [InlineData(100_000)]
    public void AByteChangedAnywhereIsRefused(int position)
    {
        WriteFile("a.bin", 200_000);
        Vault().Seal(_session, _id);
        var path = CliSessionVault.SealedPath(_session);
        var bytes = File.ReadAllBytes(path);
        bytes[position] ^= 0x01;
        File.WriteAllBytes(path, bytes);

        Assert.False(Vault().TryUnseal(_session, _id));
        Assert.False(Directory.Exists(_session));
    }

    [Fact]
    public void AFileSealedForAnotherSessionIsRefused()
    {
        WriteFile("a.bin", 100);
        Vault().Seal(_session, _id);

        Assert.False(Vault().TryUnseal(_session, Guid.NewGuid()));
    }

    [Fact]
    public void AFileSealedInTheFirstFormatIsStillRestored()
    {
        var content = WriteFile("a.bin", 5_000);
        using var archive = new MemoryStream();
        ZipFile.CreateFromDirectory(_session, archive, CompressionLevel.Fastest, includeBaseDirectory: false);
        var plaintext = archive.ToArray();
        var nonce = RandomNumberGenerator.GetBytes(12);
        var ciphertext = new byte[plaintext.Length];
        var tag = new byte[16];
        using (var gcm = new AesGcm(_key, 16)) gcm.Encrypt(nonce, plaintext, ciphertext, tag, _id.ToByteArray());
        Directory.Delete(_session, recursive: true);
        File.WriteAllBytes(CliSessionVault.SealedPath(_session), [.. "LARISESS1"u8, .. nonce, .. tag, .. ciphertext]);

        Assert.True(Vault().TryUnseal(_session, _id));
        Assert.Equal(content, File.ReadAllBytes(Path.Combine(_session, "a.bin")));
    }
}
