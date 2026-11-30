using System.Security.Cryptography;
using System.Text;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Runtime.Agents.Files;

namespace Lari.AI.Runtime.Agents.Execution.Cli;

/// <summary>What one collection kept and what it left out (with a fixed reason for each file left out).</summary>
public sealed record CliArtifactCollection(IReadOnlyList<AttemptFile> Files, IReadOnlyList<SkippedAttemptFile> Skipped);

/// <summary>
/// Collects the text files a CLI wrote under the reserved <c>artifacts/</c> directory of its workspace once the attempt has
/// completed, and stores them through <see cref="IAgentFileStore"/> for the run's tenant and user (attached to the run's chat
/// session when it has one). Links are never followed, every limit of the profile applies, content must be strict UTF-8
/// text, and every file that is not kept is listed with a reason instead of being dropped silently. Modeled on
/// <see cref="CliAttachmentStager"/>, in the other direction.
/// </summary>
public static class CliArtifactCollector
{
    /// <summary>Name of the reserved directory in the workspace.</summary>
    public const string Directory = "artifacts";

    /// <summary>Directories below <c>artifacts/</c> that are searched; deeper files are skipped.</summary>
    public const int MaxDepth = 3;

    /// <summary>
    /// Collects the files the CLI wrote under <c>artifacts/</c> and stores the ones that pass the limits of <paramref name="options"/>; the others are listed with the reason.
    /// </summary>
    public static async Task<CliArtifactCollection> CollectAsync(
        IAgentFileStore files,
        CliArtifactOptions options,
        string workspace,
        string tenantId,
        string userId,
        string? sessionId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(options);
        var root = Path.Combine(workspace, Directory);
        var kept = new List<AttemptFile>();
        var skipped = new List<SkippedAttemptFile>();
        if (!System.IO.Directory.Exists(root) || IsLink(root)) return new CliArtifactCollection(kept, skipped);

        var allowed = new HashSet<string>(options.AllowedExtensions.Select(e => e.ToLowerInvariant()), StringComparer.Ordinal);
        long total = 0;
        List<(string Path, string Relative)> candidates;
        try { candidates = Enumerate(root, string.Empty, 1, skipped).ToList(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The directory cannot be listed: nothing is kept, and the run itself is not failed by it.
            skipped.Add(new SkippedAttemptFile(Directory + "/", "unreadable"));
            return new CliArtifactCollection(kept, skipped);
        }
        foreach (var (path, relative) in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (IsLink(path)) { skipped.Add(new(relative, "link")); continue; }
            if (!allowed.Contains(Path.GetExtension(path).ToLowerInvariant())) { skipped.Add(new(relative, "extension not allowed")); continue; }
            if (kept.Count >= options.MaxFiles) { skipped.Add(new(relative, "too many files")); continue; }
            var length = new FileInfo(path).Length;
            if (length > options.MaxFileBytes) { skipped.Add(new(relative, "file too large")); continue; }
            if (total + length > options.MaxTotalBytes) { skipped.Add(new(relative, "total size exceeded")); continue; }

            byte[] raw;
            try
            {
                await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, useAsync: true);
                using var memory = new MemoryStream();
                await stream.CopyToAsync(memory, cancellationToken);
                raw = memory.ToArray();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                skipped.Add(new(relative, "unreadable"));
                continue;
            }
            if (raw.Length > options.MaxFileBytes) { skipped.Add(new(relative, "file too large")); continue; }
            if (!CliTextDecoder.TryDecode(raw, out var text)) { skipped.Add(new(relative, "not UTF-8 text")); continue; }
            // The stored copy and its hash are of the text, without a byte-order mark.
            var bytes = Encoding.UTF8.GetBytes(text);
            if (total + bytes.Length > options.MaxTotalBytes) { skipped.Add(new(relative, "total size exceeded")); continue; }

            try
            {
                using var content = new MemoryStream(bytes);
                var saved = await files.SaveAsync(content, Path.GetFileName(path), "text/plain", tenantId, userId, cancellationToken);
                if (!string.IsNullOrEmpty(sessionId))
                    saved = await files.AttachToSessionAsync(saved.FileId, tenantId, userId, sessionId, cancellationToken) ?? saved;
                total += bytes.Length;
                kept.Add(new AttemptFile(saved.FileId, relative, Directory + "/" + relative, bytes.Length, Convert.ToHexString(SHA256.HashData(bytes))));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                skipped.Add(new(relative, "could not be stored"));
            }
        }
        return new CliArtifactCollection(kept, skipped);
    }

    /// <summary>Removes what was collected (and everything else under <c>artifacts/</c>) so a kept workspace does not hand the same files to the next attempt.</summary>
    public static void Clear(string workspace)
    {
        try
        {
            var root = Path.Combine(workspace, Directory);
            if (System.IO.Directory.Exists(root) && !IsLink(root)) System.IO.Directory.Delete(root, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    // Files in a stable order; a directory that is a link is reported and not entered.
    private static IEnumerable<(string Path, string Relative)> Enumerate(string directory, string prefix, int depth, List<SkippedAttemptFile> skipped)
    {
        var entries = System.IO.Directory.EnumerateFileSystemEntries(directory).Order(StringComparer.Ordinal).ToArray();
        foreach (var entry in entries)
        {
            var relative = prefix + Path.GetFileName(entry);
            if (System.IO.Directory.Exists(entry))
            {
                if (IsLink(entry)) skipped.Add(new SkippedAttemptFile(relative + "/", "link"));
                else if (depth >= MaxDepth) skipped.Add(new SkippedAttemptFile(relative + "/", "too deep"));
                else
                    foreach (var inner in Enumerate(entry, relative + "/", depth + 1, skipped)) yield return inner;
                continue;
            }
            yield return (entry, relative);
        }
    }

    private static bool IsLink(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0 || new FileInfo(path).LinkTarget is not null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; }
    }
}
