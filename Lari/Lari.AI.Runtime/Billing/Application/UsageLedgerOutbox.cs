using System.Text.Json;
using Lari.AI.Core.Billing.Domain;

namespace Lari.AI.Runtime.Billing.Application;

/// <summary>
/// The durable file outbox of the ledger writer: one JSON file per parked row at
/// <c>&lt;root&gt;/&lt;instance&gt;/&lt;yyyyMMddHHmmssfff&gt;-&lt;id&gt;.json</c>, written to a temporary file and renamed, so a reader never sees a
/// partial row. <c>&lt;instance&gt;</c> is the machine (pod) name, so replicas never share a folder; the rows of an instance that
/// is gone stay as orphans that another instance replays once they are old enough.
/// </summary>
public sealed class UsageLedgerOutbox
{
    private const string FileExtension = ".json";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.General);

    private readonly object _gate = new();
    private readonly long _maxBytes;
    private long _ownBytes = -1;

    /// <summary>
    /// Creates the outbox in the folder <paramref name="rootPath"/>, with <paramref name="maxBytes"/> as the limit for what this instance keeps; <paramref name="instanceName"/> separates the files of each instance.
    /// </summary>
    public UsageLedgerOutbox(string rootPath, long maxBytes, string? instanceName = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootPath);
        RootPath = Path.GetFullPath(rootPath);
        InstanceName = Sanitize(string.IsNullOrWhiteSpace(instanceName) ? Environment.MachineName : instanceName);
        _maxBytes = maxBytes;
    }

    /// <summary>The folder that holds the outbox files.</summary>
    public string RootPath { get; }

    /// <summary>Name of the instance that owns the files.</summary>
    public string InstanceName { get; }

    /// <summary>The folder of this instance.</summary>
    public string InstanceDirectory => Path.Combine(RootPath, InstanceName);

    /// <summary>Parks the row. <c>false</c> when the cap is reached or the disk refuses: the row is then lost, and the caller says so.</summary>
    public bool TryPark(EmbeddingUsageRecord record)
    {
        try
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(record, JsonOptions);
            lock (_gate)
            {
                Directory.CreateDirectory(InstanceDirectory);
                _ownBytes = _ownBytes < 0 ? SumBytes(InstanceDirectory) : _ownBytes;
                if (_ownBytes + bytes.Length > _maxBytes)
                {
                    return false;
                }

                var name = $"{DateTimeOffset.UtcNow:yyyyMMddHHmmssfff}-{record.Id:N}";
                var temporary = Path.Combine(InstanceDirectory, name + ".tmp");
                File.WriteAllBytes(temporary, bytes);
                File.Move(temporary, Path.Combine(InstanceDirectory, name + FileExtension), overwrite: true);
                _ownBytes += bytes.Length;
                return true;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>The parked files of this instance, oldest first.</summary>
    public IReadOnlyList<string> ListOwn() => List(InstanceDirectory);

    /// <summary>How many rows this instance has parked (the value of the <c>lari.ledger.outbox_pending</c> gauge).</summary>
    public int PendingCount()
    {
        try
        {
            return Directory.Exists(InstanceDirectory)
                ? Directory.EnumerateFiles(InstanceDirectory, "*" + FileExtension).Count()
                : 0;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    /// <summary>
    /// The parked files of the other instances' folders whose last write is older than <paramref name="minimumAge"/>, oldest first.
    /// A file that young might still belong to a live instance that is about to replay it itself.
    /// </summary>
    public IReadOnlyList<string> ListOrphans(TimeSpan minimumAge, DateTimeOffset now)
    {
        var files = new List<string>();
        try
        {
            if (!Directory.Exists(RootPath))
            {
                return files;
            }

            foreach (var directory in Directory.EnumerateDirectories(RootPath))
            {
                if (string.Equals(Path.GetFileName(directory), InstanceName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                files.AddRange(List(directory).Where(file => now - File.GetLastWriteTimeUtc(file) >= minimumAge));
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }

        return files.OrderBy(Path.GetFileName, StringComparer.Ordinal).ToArray();
    }

    /// <summary>Reads a parked row; <c>null</c> when the file is not a readable row.</summary>
    public static EmbeddingUsageRecord? TryRead(string file)
    {
        try
        {
            return JsonSerializer.Deserialize<EmbeddingUsageRecord>(File.ReadAllBytes(file), JsonOptions);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>Deletes a replayed file (and keeps the size account of this instance's folder right).</summary>
    public void Remove(string file)
    {
        try
        {
            var length = new FileInfo(file).Length;
            File.Delete(file);
            lock (_gate)
            {
                if (_ownBytes >= 0 && string.Equals(Path.GetDirectoryName(file), InstanceDirectory, StringComparison.OrdinalIgnoreCase))
                {
                    _ownBytes = Math.Max(0, _ownBytes - length);
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>Sets an unreadable file aside so it stops blocking the replay; an operator can inspect it.</summary>
    public void Quarantine(string file)
    {
        try
        {
            File.Move(file, file + ".bad", overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static IReadOnlyList<string> List(string directory)
    {
        try
        {
            return Directory.Exists(directory)
                ? Directory.EnumerateFiles(directory, "*" + FileExtension).OrderBy(Path.GetFileName, StringComparer.Ordinal).ToArray()
                : [];
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static long SumBytes(string directory)
        => Directory.EnumerateFiles(directory, "*" + FileExtension).Sum(file => new FileInfo(file).Length);

    private static string Sanitize(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(name.Select(character => invalid.Contains(character) ? '_' : character).ToArray()).Trim('.', ' ');
        return cleaned.Length == 0 ? "instance" : cleaned;
    }
}
