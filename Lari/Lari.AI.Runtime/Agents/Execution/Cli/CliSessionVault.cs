using System.IO.Compression;
using System.Security.Cryptography;
using Lari.AI.Runtime.Shared.Files;

namespace Lari.AI.Runtime.Agents.Execution.Cli;

/// <summary>
/// Keeps a resumable CLI session encrypted at rest. A session directory holds the CLI's transcript, so while no attempt is
/// running it is packed into one AES-256-GCM file (<c>&lt;id&gt;.sealed</c>) and the plaintext directory is removed; the next
/// resumed attempt unpacks it again. The session id is bound as associated data, so a sealed file cannot be moved to
/// another session, and any tampering fails authentication instead of reaching the CLI.
/// </summary>
/// <remarks>
/// The archive is encrypted and decrypted in chunks of 64 KiB, so the memory used does not grow with the session. Each chunk
/// has its own tag and binds the session id, its position and whether it is the last one, so chunks cannot be reordered,
/// removed or cut off the end. A file written in the earlier single-block format is still restored; an earlier version of
/// this library cannot read the chunked format.
/// </remarks>
public sealed class CliSessionVault
{
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private static readonly byte[] Magic = "LARISESS1"u8.ToArray();

    private readonly byte[] _key;

    /// <summary>
    /// Creates a vault from a 32-byte key. Throws <see cref="ArgumentException"/> for another length.
    /// </summary>
    public CliSessionVault(byte[] key)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (key.Length != 32) throw new ArgumentException("The session encryption key must be 32 bytes.", nameof(key));
        _key = (byte[])key.Clone();
    }

    /// <summary>Returns a vault for a base64 key, or <c>null</c> when none is configured.</summary>
    public static CliSessionVault? FromConfiguration(string? base64Key)
    {
        if (string.IsNullOrWhiteSpace(base64Key)) return null;
        return new CliSessionVault(Convert.FromBase64String(base64Key));
    }

    /// <summary>True when <paramref name="base64Key"/> is a valid 256-bit key.</summary>
    public static bool IsValidKey(string? base64Key)
    {
        if (string.IsNullOrWhiteSpace(base64Key)) return false;
        try { return Convert.FromBase64String(base64Key).Length == 32; }
        catch (FormatException) { return false; }
    }

    /// <summary>The path of the sealed (encrypted) file of a session directory.</summary>
    public static string SealedPath(string sessionDirectory) => sessionDirectory + ".sealed";

    /// <summary>
    /// The folder that holds every session directory and sealed file: <see cref="CliAgentOptions.SessionsRoot"/> when set (a shared volume,
    /// so a session resumes on any pod), otherwise <c>sessions</c> under the attempt root of this process.
    /// </summary>
    public static string SessionsRoot(CliAgentOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return options.SessionsRoot ?? Path.Combine(CliWorkspaceJanitor.RootFor(options), "sessions");
    }

    /// <summary>The private directory of one resumable session.</summary>
    public static string SessionDirectory(CliAgentOptions options, Guid id) => Path.Combine(SessionsRoot(options), id.ToString("N"));

    /// <summary>Encrypts <paramref name="sessionDirectory"/> into its sealed file and removes the plaintext.</summary>
    public void Seal(string sessionDirectory, Guid id)
    {
        if (!Directory.Exists(sessionDirectory)) return;
        var target = SealedPath(sessionDirectory);
        var temporary = target + ".tmp";
        try
        {
            using (var file = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var sealing = new CliSealingStream(file, _key, id))
            {
                // The archive is written straight into the encryption: no plaintext copy of it exists, in memory or on disk.
                ZipFile.CreateFromDirectory(sessionDirectory, sealing, CompressionLevel.Fastest, includeBaseDirectory: false);
                sealing.Complete();
            }
            File.Move(temporary, target, overwrite: true);
        }
        catch
        {
            SharedFolder.TryDelete(temporary);
            throw;
        }
        Directory.Delete(sessionDirectory, recursive: true);
    }

    /// <summary>
    /// Restores a sealed session into <paramref name="sessionDirectory"/>. Returns <c>false</c> (and leaves nothing behind)
    /// when there is no sealed file or it does not authenticate.
    /// </summary>
    public bool TryUnseal(string sessionDirectory, Guid id)
    {
        var source = SealedPath(sessionDirectory);
        if (!File.Exists(source)) return false;
        try
        {
            using (var file = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                using var archive = OpenArchive(file, id);
                if (archive is null) return false;

                if (Directory.Exists(sessionDirectory)) Directory.Delete(sessionDirectory, recursive: true);
                Directory.CreateDirectory(sessionDirectory);
                ZipFile.ExtractToDirectory(archive, sessionDirectory);
            }
            File.Delete(source);
            return true;
        }
        catch (Exception ex) when (ex is CryptographicException or InvalidDataException or IOException or UnauthorizedAccessException)
        {
            // A file that does not authenticate can never be used, so it is not kept.
            Delete(sessionDirectory);
            return false;
        }
    }

    // The plaintext archive of a sealed file, or null when the file is not a sealed session. The whole file is authenticated
    // before this returns, so nothing is extracted from a file that was changed anywhere.
    private Stream? OpenArchive(FileStream file, Guid id)
    {
        Span<byte> magic = stackalloc byte[9];
        if (file.ReadAtLeast(magic, magic.Length, throwOnEndOfStream: false) < magic.Length) return null;
        if (magic.SequenceEqual(CliSealedArchiveStream.Magic))
        {
            var archive = CliSealedArchiveStream.Open(file, _key, id);
            archive?.Authenticate();
            return archive;
        }

        return magic.SequenceEqual(Magic) ? OpenSingleBlockArchive(file, id) : null;
    }

    // The format of earlier versions: one GCM block over the whole archive, which can only be decrypted in one piece.
    private MemoryStream? OpenSingleBlockArchive(FileStream file, Guid id)
    {
        var rest = file.Length - file.Position;
        if (rest < NonceSize + TagSize || rest > Array.MaxLength) return null;
        var bytes = new byte[rest];
        file.ReadExactly(bytes);
        var plaintext = new byte[bytes.Length - NonceSize - TagSize];
        using var gcm = new AesGcm(_key, TagSize);
        gcm.Decrypt(bytes.AsSpan(0, NonceSize), bytes.AsSpan(NonceSize + TagSize), bytes.AsSpan(NonceSize, TagSize), plaintext, id.ToByteArray());
        return new MemoryStream(plaintext);
    }

    /// <summary>Removes a session's plaintext directory and its sealed file.</summary>
    public static bool Delete(string sessionDirectory)
    {
        // Several replicas sweep a shared sessions folder: a directory or sealed file that another replica removed first is not an error.
        var removedDirectory = SharedFolder.TryDeleteDirectory(sessionDirectory, recursive: true);
        var removedSealed = SharedFolder.TryDelete(SealedPath(sessionDirectory));
        return removedDirectory || removedSealed;
    }
}
