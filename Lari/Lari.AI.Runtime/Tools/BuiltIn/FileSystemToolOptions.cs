namespace Lari.AI.Runtime.Tools.BuiltIn;

/// <summary>
/// Size limits of the built-in file tools (<c>write_file</c> and <c>replace_text</c>). The host binds them from <c>Lari:Files</c>
/// (<c>MaxFileBytes</c>, <c>MaxWorkspaceBytes</c>, <c>MaxTenantBytes</c>, <c>MaxLineCharacters</c>); a value of zero or less turns that limit off.
/// </summary>
public sealed class FileSystemToolOptions
{
    /// <summary>The default for <see cref="MaxFileBytes"/>: 10 MB.</summary>
    public const long DefaultMaxFileBytes = 10L * 1024 * 1024;

    /// <summary>The default for <see cref="MaxWorkspaceBytes"/>: 500 MB.</summary>
    public const long DefaultMaxWorkspaceBytes = 500L * 1024 * 1024;

    /// <summary>The default for <see cref="MaxLineCharacters"/>: 4,000 characters.</summary>
    public const int DefaultMaxLineCharacters = 4_000;

    /// <summary>The most bytes one file written by a tool may have after the write.</summary>
    public long MaxFileBytes { get; set; } = DefaultMaxFileBytes;

    /// <summary>
    /// The most bytes the files of one workspace session may hold in total (the directory of the tenant, user and session; the
    /// working directory when the call has no session). A write that would pass it is refused.
    /// </summary>
    public long MaxWorkspaceBytes { get; set; } = DefaultMaxWorkspaceBytes;

    /// <summary>
    /// The most bytes the workspace sessions of all users of one tenant may hold in total. Zero or less (the default) turns it off:
    /// measuring a tenant reads every file of the tenant on each write. A write that would pass it is refused.
    /// </summary>
    public long MaxTenantBytes { get; set; }

    /// <summary>
    /// The most characters of one line the read, search and find tools return; a longer line is cut and the cut says how long the
    /// line was. Files the runtime writes for the model (saved messages, uploads, saved tool output) are wrapped below this width,
    /// so nothing of them is lost. A value of zero or less turns the limit off.
    /// </summary>
    public int MaxLineCharacters { get; set; } = DefaultMaxLineCharacters;
}
