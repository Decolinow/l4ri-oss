namespace Lari.AI.Runtime.Shared.Files;

/// <summary>
/// Deletes in a folder that other replicas sweep at the same moment (a shared <c>ReadWriteMany</c> volume). Every replica runs the
/// retention sweeps, so two of them can enumerate the same expired file and race to remove it: the one that loses must see
/// "already gone", not an error that aborts the rest of its pass.
/// </summary>
public static class SharedFolder
{
    /// <summary>
    /// Removes one file. Returns <c>true</c> when this call removed it, and <c>false</c> when it was already gone (another replica removed
    /// it), is younger than <paramref name="onlyIfWrittenBefore"/> (rechecked here, just before the delete, because the sweep may have
    /// listed it earlier and a replica may have written it since) or is held by someone else (an exclusive lease on the file, so a sweeper
    /// never removes a file that another sweeper or a reader has open; the next pass tries again).
    /// </summary>
    public static bool TryDelete(string path, DateTime? onlyIfWrittenBefore = null)
    {
        try
        {
            if (!File.Exists(path)) return false;
            if (onlyIfWrittenBefore is { } cutoff && File.GetLastWriteTimeUtc(path) >= cutoff) return false;
            ClearReadOnly(path);
            try
            {
                // The lease and the delete are one operation: the file goes when the handle closes, and only one opener can hold it.
                using var lease = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None, 1, FileOptions.DeleteOnClose);
                return true;
            }
            catch (UnauthorizedAccessException) when (File.Exists(path))
            {
                // A file system that refuses the delete-on-close open: rename to a unique name first (only one caller wins the move,
                // and a file already pending deletion cannot be moved), then delete the renamed file.
                var renamed = $"{path}.{Guid.NewGuid():N}.deleting";
                File.Move(path, renamed);
                File.Delete(renamed);
                return true;
            }
        }
        catch (Exception exception) when (IsAlreadyGone(exception))
        {
            return false;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Held open by another process, or refused: leave it for the next pass.
            return false;
        }
    }

    /// <summary>Removes one directory (and everything under it when <paramref name="recursive"/>). <c>false</c> when it is already gone or busy.</summary>
    public static bool TryDeleteDirectory(string path, bool recursive)
    {
        try
        {
            if (!Directory.Exists(path)) return false;
            Directory.Delete(path, recursive);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Gone (DirectoryNotFoundException is an IOException), not empty any more, or busy: another replica owns it.
            return false;
        }
    }

    /// <summary>True for the exceptions a delete raises when another replica removed the file or its folder first.</summary>
    public static bool IsAlreadyGone(Exception exception) => exception is FileNotFoundException or DirectoryNotFoundException;

    private static void ClearReadOnly(string path)
    {
        var attributes = File.GetAttributes(path);
        if ((attributes & FileAttributes.ReadOnly) != 0) File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
    }
}
