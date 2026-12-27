using System.Text;
using System.Security.Cryptography;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Agents.Files;
using Lari.AI.Runtime.Shared.Files;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Tools.Application;

/// <summary>
/// Writes tool output to files under <c>.lari-temp/tool-output</c> and deletes them after the retention time.
/// </summary>
public sealed class DefaultToolOutputMaterializer : IToolOutputMaterializer
{
    private const string TemporaryDirectoryName = ".lari-temp";
    private const string OutputDirectoryName = "tool-output";
    private const int WrapWidth = 2_000;
    private readonly string _workingDirectory;
    private readonly IAgentWorkspaceDirectory? _workspaceDirectory;
    private readonly TimeSpan _retention;
    private readonly TimeProvider _clock;
    private readonly ILogger<DefaultToolOutputMaterializer>? _logger;
    private readonly TimeSpan _sweepInterval;
    private readonly object _sweepGate = new();
    private DateTimeOffset? _lastSweepAt;

    /// <summary>
    /// Creates the materializer; <paramref name="retention"/> is how long the files are kept and <paramref name="sweepInterval"/> how often expired ones are swept.
    /// </summary>
    public DefaultToolOutputMaterializer(
        string? workingDirectory = null,
        TimeSpan? retention = null,
        TimeProvider? clock = null,
        ILogger<DefaultToolOutputMaterializer>? logger = null,
        IAgentWorkspaceDirectory? workspaceDirectory = null,
        TimeSpan? sweepInterval = null)
    {
        _sweepInterval = sweepInterval ?? TimeSpan.FromMinutes(10);
        _workingDirectory = Path.GetFullPath(
            workingDirectory ?? Directory.GetCurrentDirectory());
        _workspaceDirectory = workspaceDirectory;
        _retention = retention ?? TimeSpan.FromHours(24);
        if (_retention <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(retention), "Retention must be greater than zero.");
        }

        _clock = clock ?? TimeProvider.System;
        _logger = logger;
    }

    /// <inheritdoc />
    public ValueTask<string> MaterializeAsync(
        ToolInvocationContext context,
        string? output,
        int maxInlineCharacters,
        CancellationToken cancellationToken = default)
        => MaterializeAsync(context, output, maxInlineCharacters, ToolResponseLimits.DefaultMaxLines, cancellationToken);

    /// <inheritdoc />
    public async ValueTask<string> MaterializeAsync(
        ToolInvocationContext context,
        string? output,
        int maxInlineCharacters,
        int maxInlineLines,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        maxInlineLines = maxInlineLines > 0 ? maxInlineLines : ToolResponseLimits.DefaultMaxLines;

        var value = output ?? string.Empty;
        await CleanupIfDueAsync(cancellationToken).ConfigureAwait(false);

        var characterLimit = Math.Max(256, maxInlineCharacters);
        var overLines = ToolResponseLimits.CountLogicalLines(value) > maxInlineLines;
        var overCharacters = value.Length > characterLimit;
        if (!overLines && !overCharacters)
        {
            return value;
        }

        try
        {
            var path = BuildOutputPath(context);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(
                path,
                WrapLongLines(value),
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                cancellationToken).ConfigureAwait(false);

            var relativePath = Path.GetRelativePath(
                    ResolveOutputWorkspace(context),
                    path)
                .Replace(Path.DirectorySeparatorChar, '/');
            if (overLines)
            {
                return $"Tool output exceeded {maxInlineLines} lines and was saved to '{relativePath}'. "
                    + "Use read_file with this path and a line range to inspect it.";
            }

            // Over the character limit only: keep the head inline and save everything, so no part of the result is lost.
            return $"{value[..characterLimit]}\n[tool response is {value.Length} characters; the first {characterLimit} are shown. "
                + $"The complete result was saved to '{relativePath}': use read_file with this path and a line range to read the rest.]";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger?.LogWarning(
                exception,
                "Could not materialize tool output for run {RunId} and tool use {ToolUseId}.",
                context.RunId.Value,
                context.ToolUseId);
            return (overLines ? $"Tool output exceeded {maxInlineLines} lines but could not be saved. " : "Tool output exceeded the inline limit but could not be saved. ")
                + $"Materialization error: {exception.Message}\n"
                + ToolResponseLimits.Bound(value, maxInlineCharacters);
        }
    }

    /// <summary>Wraps lines longer than the read width so the file tools return all of them; text without such a line is unchanged.</summary>
    private static string WrapLongLines(string value)
    {
        var lineLength = 0;
        foreach (var character in value)
        {
            if (character is '\n' or '\r')
            {
                lineLength = 0;
            }
            else if (++lineLength > WrapWidth)
            {
                return Lari.AI.Runtime.Conversations.LargeInput.LargeInputText.Normalize(value, WrapWidth).Text;
            }
        }

        return value;
    }

    /// <summary>
    /// Runs the retention sweep at most once per <c>sweepInterval</c>. Tool calls
    /// use this path so that a busy host does not walk the workspace tree on
    /// every call; the background <see cref="ToolOutputCleanupService"/> uses
    /// <see cref="CleanupExpiredAsync"/> directly.
    /// </summary>
    private async ValueTask<int> CleanupIfDueAsync(CancellationToken cancellationToken)
    {
        var now = _clock.GetUtcNow();
        lock (_sweepGate)
        {
            if (_lastSweepAt is { } last && now - last < _sweepInterval)
            {
                return 0;
            }

            _lastSweepAt = now;
        }

        return await CleanupExpiredAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Deletes the expired files and returns how many.</summary>
    public async ValueTask<int> CleanupExpiredAsync(
        CancellationToken cancellationToken = default)
    {
        lock (_sweepGate)
        {
            _lastSweepAt = _clock.GetUtcNow();
        }

        var cutoff = _clock.GetUtcNow() - _retention;
        var deleted = 0;
        foreach (var file in EnumerateOutputFiles())
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                // Younger files are left alone (rechecked just before the delete); a file another replica removed first is not an error.
                if (SharedFolder.TryDelete(file, cutoff.UtcDateTime)) deleted++;
            }
            catch (Exception exception) when (SharedFolder.IsAlreadyGone(exception))
            {
                // Another replica's cleanup pass won the race.
            }
            catch (IOException exception)
            {
                _logger?.LogWarning(exception, "Could not remove expired tool output file {Path}.", file);
            }
            catch (UnauthorizedAccessException exception)
            {
                _logger?.LogWarning(exception, "Could not remove expired tool output file {Path}.", file);
            }
        }

        return deleted;
    }

    private string BuildOutputPath(ToolInvocationContext context)
    {
        var tenantSegment = SafeSegment(context.TenantId, "default-tenant");
        var runSegment = context.RunId.Value == Guid.Empty
            ? "unknown-run"
            : context.RunId.Value.ToString("N");
        var toolSegment = SafeSegment(context.ToolUseId, "tool-use");
        var workspace = ResolveOutputWorkspace(context);
        var outputRoot = Path.GetFullPath(Path.Combine(
            workspace,
            TemporaryDirectoryName,
            OutputDirectoryName));
        var path = Path.GetFullPath(Path.Combine(
            outputRoot,
            tenantSegment,
            runSegment,
            $"{toolSegment}.txt"));

        var relative = Path.GetRelativePath(
            outputRoot,
            path);
        if (relative.StartsWith("..", StringComparison.Ordinal)
            || Path.IsPathRooted(relative))
        {
            throw new InvalidOperationException("The generated tool output path escaped its temporary root.");
        }

        return path;
    }

    private string ResolveOutputWorkspace(ToolInvocationContext context)
        => AgentWorkspacePaths.Resolve(_workspaceDirectory, _workingDirectory, context);

    /// <summary>
    /// Sweep roots: the agent workspace root (where per-session tool output is
    /// written) and the working directory (where output written without a
    /// session lands). Sessions live under the workspace root, so walking only
    /// the working directory missed them.
    /// </summary>
    private IEnumerable<string> SweepRoots()
    {
        var roots = new List<string>(2);
        if (_workspaceDirectory is not null)
        {
            roots.Add(Path.GetFullPath(_workspaceDirectory.RootDirectory));
        }

        roots.Add(_workingDirectory);
        return roots.Distinct(StringComparer.OrdinalIgnoreCase);
    }

    private IEnumerable<string> EnumerateOutputFiles()
    {
        foreach (var root in SweepRoots())
        {
            if (!Directory.Exists(root))
            {
                continue;
            }

            var temporaryDirectories = Directory.EnumerateDirectories(
                root,
                TemporaryDirectoryName,
                SearchOption.AllDirectories)
                .Append(Path.Combine(root, TemporaryDirectoryName));

            foreach (var temporaryDirectory in temporaryDirectories.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var outputRoot = Path.Combine(temporaryDirectory, OutputDirectoryName);
                if (!Directory.Exists(outputRoot))
                {
                    continue;
                }

                foreach (var file in Directory.EnumerateFiles(outputRoot, "*.txt", SearchOption.AllDirectories))
                {
                    yield return file;
                }
            }
        }
    }

    private static string SafeSegment(string? value, string fallback)
    {
        if (string.IsNullOrEmpty(value))
        {
            return fallback;
        }

        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(digest).ToLowerInvariant();
    }
}
