using System.Security.Cryptography;
using Lari.AI.Core.Secrets.Ports;

namespace Lari.AI.Runtime.Secrets.Recryption;

/// <summary>How a run of <see cref="SecretRecryptionService"/> ended, or that it still goes on.</summary>
public enum RecryptionRunState
{
    /// <summary>The run is going on in the background.</summary>
    Running,

    /// <summary>Every source was read to the end.</summary>
    Completed,

    /// <summary>The run could not start or stopped on an error (see the report).</summary>
    Failed,

    /// <summary>The host stopped before the run finished; running it again continues where the stored values are not current yet.</summary>
    Cancelled
}

/// <summary>What one pass found in one store of encrypted values.</summary>
/// <param name="Source">The store that was read.</param>
/// <param name="Scanned">Encrypted values read.</param>
/// <param name="AlreadyCurrent">Values already written with the current key (<c>v3:{keyId}:{nonce}</c>); they are not touched.</param>
/// <param name="Rewritten">Values re-encrypted with the current key in this pass.</param>
/// <param name="WouldRewrite">Values that depend on a retired key and that a dry run did not rewrite.</param>
/// <param name="Unreadable">Values no configured key opens (the key that wrote them is not in <c>LARI_ENCRYPTION_PREVIOUS_KEYS</c>, or the value is damaged).</param>
/// <param name="Skipped">Values that changed while the pass ran; a later pass takes them.</param>
/// <param name="Incomplete">Whether the store could not be read to the end in this pass (a page limit was reached).</param>
/// <param name="Error">The error that stopped this store, or <see langword="null"/>.</param>
public sealed record RecryptionSourceReport(
    string Source,
    long Scanned,
    long AlreadyCurrent,
    long Rewritten,
    long WouldRewrite,
    long Unreadable,
    long Skipped,
    bool Incomplete,
    string? Error)
{
    /// <summary>Values still under a key other than the current one, or that could not be moved.</summary>
    public long Remaining => WouldRewrite + Unreadable + Skipped;

    /// <summary>Whether the store was read to the end and nothing in it depends on a retired key.</summary>
    public bool IsClean => Error is null && !Incomplete && Remaining == 0;
}

/// <summary>The progress or the result of one run of <see cref="SecretRecryptionService"/>.</summary>
/// <param name="RunId">The id of the run.</param>
/// <param name="State">Whether it is running, completed, failed or cancelled.</param>
/// <param name="DryRun">Whether it only counted.</param>
/// <param name="CurrentKeyId">The id of the key values are written with (a short hash, not the key).</param>
/// <param name="StartedAt">When it started.</param>
/// <param name="FinishedAt">When it ended; <see langword="null"/> while it runs.</param>
/// <param name="Sources">What each store holds, in the order they are read.</param>
/// <param name="Error">Why the run failed, or <see langword="null"/>.</param>
public sealed record RecryptionRunReport(
    Guid RunId,
    RecryptionRunState State,
    bool DryRun,
    string? CurrentKeyId,
    DateTimeOffset StartedAt,
    DateTimeOffset? FinishedAt,
    IReadOnlyList<RecryptionSourceReport> Sources,
    string? Error)
{
    /// <summary>Values that still depend on a retired key, summed over the stores read.</summary>
    public long RemainingUnderOldKeys => Sources.Sum(source => source.Remaining);

    /// <summary>
    /// Whether a retired key can be removed from <c>LARI_ENCRYPTION_PREVIOUS_KEYS</c>: the run completed, every store was read to the end
    /// and no value depends on a key other than the current one. A key may still be needed by the data-protection key ring (about 90
    /// days after a rotation) and by values written by a replica that still ran the old key when this run read its store.
    /// </summary>
    public bool CanRemovePreviousKeys => State == RecryptionRunState.Completed && Error is null && Sources.Count > 0 && Sources.All(source => source.IsClean);
}

/// <summary>The counters of one store during a pass; thread safe.</summary>
public sealed class RecryptionTally
{
    private long _scanned;
    private long _current;
    private long _rewritten;
    private long _wouldRewrite;
    private long _unreadable;
    private long _skipped;

    /// <summary>Set when the store could not be read to the end.</summary>
    public bool Incomplete { get; set; }

    /// <summary>The error that stopped the store.</summary>
    public string? Error { get; set; }

    internal void Scanned() => Interlocked.Increment(ref _scanned);

    internal void Current() => Interlocked.Increment(ref _current);

    internal void Rewritten() => Interlocked.Increment(ref _rewritten);

    internal void WouldRewrite() => Interlocked.Increment(ref _wouldRewrite);

    internal void Unreadable() => Interlocked.Increment(ref _unreadable);

    internal void Skipped() => Interlocked.Increment(ref _skipped);

    internal RecryptionSourceReport Snapshot(string source) => new(
        source,
        Interlocked.Read(ref _scanned),
        Interlocked.Read(ref _current),
        Interlocked.Read(ref _rewritten),
        Interlocked.Read(ref _wouldRewrite),
        Interlocked.Read(ref _unreadable),
        Interlocked.Read(ref _skipped),
        Incomplete,
        Error);
}

/// <summary>What a source needs while it reads its store: the encryption service, the tenants, and the counters.</summary>
public sealed class RecryptionPass
{
    /// <summary>Creates the pass.</summary>
    public RecryptionPass(IKeyAwareSecretEncryption encryption, IReadOnlyList<string> tenantIds, bool dryRun, RecryptionTally tally, TimeProvider time)
    {
        Encryption = encryption;
        TenantIds = tenantIds;
        DryRun = dryRun;
        Tally = tally;
        Time = time;
    }

    /// <summary>The service that decrypts with every configured key and encrypts with the current one.</summary>
    public IKeyAwareSecretEncryption Encryption { get; }

    /// <summary>Every tenant of the install, deleted ones included.</summary>
    public IReadOnlyList<string> TenantIds { get; }

    /// <summary>Whether the pass only counts.</summary>
    public bool DryRun { get; }

    /// <summary>The counters of the store being read.</summary>
    public RecryptionTally Tally { get; }

    /// <summary>The clock of the host.</summary>
    public TimeProvider Time { get; }

    /// <summary>
    /// Looks at one stored value. Returns the value to store instead (the same text encrypted with the current key) when the value
    /// depends on another key and this is not a dry run; <see langword="null"/> otherwise. Call <see cref="Wrote"/> after storing it.
    /// </summary>
    public (string CipherText, string Iv)? Process(string cipherText, string iv)
    {
        Tally.Scanned();
        if (string.Equals(Encryption.KeyIdOf(iv), Encryption.CurrentKeyId, StringComparison.Ordinal))
        {
            Tally.Current();
            return null;
        }

        string plain;
        try
        {
            plain = Encryption.Decrypt(cipherText, iv);
        }
        catch (Exception exception) when (exception is CryptographicException or FormatException or ArgumentException)
        {
            Tally.Unreadable();
            return null;
        }

        if (DryRun)
        {
            Tally.WouldRewrite();
            return null;
        }

        var (next, nextIv) = Encryption.Encrypt(plain);
        return (next, nextIv);
    }

    /// <summary>Records that a value returned by <see cref="Process"/> was stored (<see langword="true"/>) or left because it changed meanwhile.</summary>
    public void Wrote(bool stored)
    {
        if (stored)
        {
            Tally.Rewritten();
        }
        else
        {
            Tally.Skipped();
        }
    }
}

/// <summary>One store of encrypted values that <see cref="SecretRecryptionService"/> reads and rewrites.</summary>
public interface ISecretRecryptionSource
{
    /// <summary>The name shown in the report.</summary>
    string Name { get; }

    /// <summary>Reads the whole store, re-encrypting each value that does not use the current key (see <see cref="RecryptionPass.Process"/>).</summary>
    ValueTask ScanAsync(RecryptionPass pass, CancellationToken cancellationToken);
}
