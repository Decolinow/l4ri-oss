using Lari.AI.Storage.Configuration;
using Microsoft.Extensions.Configuration;

namespace Lari.AI.Hosting;

/// <summary>
/// Start-up check of the folders the API writes to on local disk. The agent workspace
/// (<c>Agent:WorkspaceDirectory</c>), the CLI agent root (<c>Runtime:CliAgents:WorkspaceRoot</c>), the data protection key ring
/// (<c>Lari:DataProtection:KeysPath</c>) and the <c>storage-local</c> provider folder (<c>Modules:storage:local:RootPath</c>
/// plus <c>BasePath</c>) must not be equal to, inside or a parent of one another: a nested workspace would put temporary files
/// (uploads, tool output) in the folder that holds durable objects, and a volume mounted for one would hide the other.
/// The ledger outbox and the export temp folder are meant to live inside the workspace, so that pair is allowed.
/// A failure names both settings.
/// </summary>
public static class LocalDiskLayoutValidator
{
    internal const string WorkspaceSetting = "Agent:WorkspaceDirectory";
    internal const string CliRootSetting = "Runtime:CliAgents:WorkspaceRoot";
    internal const string KeysPathSetting = "Lari:DataProtection:KeysPath";
    internal const string CliSessionsSetting = "Runtime:CliAgents:SessionsRoot";
    internal const string StorageLocalSetting = "Modules:storage:local:RootPath";
    internal const string LedgerOutboxSetting = "Billing:Ledger:Outbox:Path";
    internal const string ExportTempSetting = "Billing:Export:TempPath";

    internal sealed record LocalDiskPath(string Setting, string FullPath);

    /// <summary>Reads the effective folders from <paramref name="configuration"/> and fails when two of them overlap.</summary>
    public static void Validate(IConfiguration configuration)
        => Validate(Resolve(configuration));

    /// <summary>The folders in use, as full paths. A setting that is not set contributes nothing (or its default).</summary>
    internal static IReadOnlyList<LocalDiskPath> Resolve(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var paths = new List<LocalDiskPath>();

        var workingDirectory = Path.GetFullPath(configuration["Agent:WorkingDirectory"] ?? Directory.GetCurrentDirectory());
        var configuredWorkspace = configuration[WorkspaceSetting];
        var workspace = Path.GetFullPath(string.IsNullOrWhiteSpace(configuredWorkspace)
            ? Path.Combine(workingDirectory, "workspace")
            : Path.IsPathRooted(configuredWorkspace)
                ? configuredWorkspace.Trim()
                : Path.Combine(workingDirectory, configuredWorkspace.Trim()));
        paths.Add(new LocalDiskPath(WorkspaceSetting, workspace));

        var cliRoot = configuration[CliRootSetting];
        if (!string.IsNullOrWhiteSpace(cliRoot) && Path.IsPathFullyQualified(cliRoot.Trim()))
        {
            paths.Add(new LocalDiskPath(CliRootSetting, Path.GetFullPath(cliRoot.Trim())));
        }

        // The sealed CLI sessions: on the shared volume (inside the workspace) in a replicated install, or under the CLI root.
        var cliSessions = configuration[CliSessionsSetting];
        if (!string.IsNullOrWhiteSpace(cliSessions) && Path.IsPathFullyQualified(cliSessions.Trim()))
        {
            paths.Add(new LocalDiskPath(CliSessionsSetting, Path.GetFullPath(cliSessions.Trim())));
        }

        var keysPath = configuration[KeysPathSetting];
        if (!string.IsNullOrWhiteSpace(keysPath) && !keysPath.Contains('\0'))
        {
            paths.Add(new LocalDiskPath(KeysPathSetting, Path.GetFullPath(keysPath.Trim())));
        }

        var rootPath = configuration["Modules:storage:local:RootPath"];
        if (string.IsNullOrEmpty(rootPath))
        {
            rootPath = configuration["STORAGE_LOCAL_ROOT_PATH"];
        }

        var localLayout = StorageLayoutOptions.FromConfiguration(configuration).GetProvider("storage-local");
        var providerFolder = Path.GetFullPath(string.IsNullOrWhiteSpace(rootPath) ? "data/storage" : rootPath.Trim());
        if (localLayout.BasePath.Length > 0)
        {
            providerFolder = Path.GetFullPath(Path.Combine(providerFolder, localLayout.BasePath));
        }

        paths.Add(new LocalDiskPath(
            localLayout.BasePath.Length > 0 ? $"{StorageLocalSetting} + Modules:storage:local:BasePath" : StorageLocalSetting,
            providerFolder));

        // Inside the workspace by design (A-01 and A-02): relative values are relative to the workspace.
        foreach (var setting in new[] { LedgerOutboxSetting, ExportTempSetting })
        {
            var value = configuration[setting];
            if (!string.IsNullOrWhiteSpace(value))
            {
                paths.Add(new LocalDiskPath(setting, Path.GetFullPath(Path.Combine(workspace, value.Trim()))));
            }
        }

        return paths;
    }

    /// <summary>Fails with a message naming both settings when two folders overlap.</summary>
    internal static void Validate(IReadOnlyList<LocalDiskPath> paths)
    {
        for (var i = 0; i < paths.Count; i++)
        {
            for (var j = i + 1; j < paths.Count; j++)
            {
                var a = paths[i];
                var b = paths[j];
                if (!Overlaps(a.FullPath, b.FullPath) || IsAllowedPair(a, b))
                {
                    continue;
                }

                throw new InvalidOperationException(
                    $"The folders of {a.Setting} ('{a.FullPath}') and {b.Setting} ('{b.FullPath}') overlap: one is equal to, " +
                    "inside or a parent of the other. Give each setting its own folder (in a container, its own volume).");
            }
        }
    }

    private static bool IsAllowedPair(LocalDiskPath a, LocalDiskPath b)
        => (a.Setting == WorkspaceSetting && IsWorkspaceChild(b.Setting))
           || (b.Setting == WorkspaceSetting && IsWorkspaceChild(a.Setting))
           // The key ring and the sealed CLI sessions of a replicated install live on the shared workspace volume, strictly inside it.
           || (a.Setting == WorkspaceSetting && IsSharedVolumeChild(b.Setting) && IsStrictlyInside(b.FullPath, a.FullPath))
           || (b.Setting == WorkspaceSetting && IsSharedVolumeChild(a.Setting) && IsStrictlyInside(a.FullPath, b.FullPath))
           // The sessions folder of the default layout is under the CLI root.
           || (a.Setting == CliRootSetting && b.Setting == CliSessionsSetting && IsStrictlyInside(b.FullPath, a.FullPath))
           || (b.Setting == CliRootSetting && a.Setting == CliSessionsSetting && IsStrictlyInside(a.FullPath, b.FullPath));

    private static bool IsWorkspaceChild(string setting)
        => setting is LedgerOutboxSetting or ExportTempSetting;

    private static bool IsSharedVolumeChild(string setting)
        => setting is KeysPathSetting or CliSessionsSetting;

    private static bool IsStrictlyInside(string path, string parent)
        => IsSameOrInside(path, parent)
           && !Path.TrimEndingDirectorySeparator(path).Equals(
               Path.TrimEndingDirectorySeparator(parent),
               OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static bool Overlaps(string a, string b)
        => IsSameOrInside(a, b) || IsSameOrInside(b, a);

    private static bool IsSameOrInside(string path, string parent)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var child = Path.TrimEndingDirectorySeparator(path);
        var root = Path.TrimEndingDirectorySeparator(parent);
        return child.Equals(root, comparison)
               || child.StartsWith(root + Path.DirectorySeparatorChar, comparison)
               || child.StartsWith(root + Path.AltDirectorySeparatorChar, comparison);
    }
}
