using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Agents.Files;
using System.ComponentModel;
using System.Globalization;
using System.Security;
using System.Text;
using System.Text.RegularExpressions;

namespace Lari.AI.Runtime.Tools.BuiltIn;

/// <summary>
/// File manipulation tools inspired by standard AI agent toolkits (like Claude Code).
/// Provides safe text-based file operations.
/// </summary>
public class FileSystemTools
{
    private const int DefaultReadLines = 150;
    private const int MaxGrepMatches = 100;
    private const int MaxListedEntries = 500;
    private const int MaxCountedLines = 2_000_000;
    private const long MaxReplaceFileBytes = 10L * 1024 * 1024;
    private const int BinarySniffBytes = 8_000;

    /// <summary>Folders a search never enters unless the include pattern names them: hidden folders and dependency or build output.</summary>
    private static readonly HashSet<string> SkippedDirectoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "node_modules", "bin", "obj", "__pycache__", "tmp", "temp",
    };

    private readonly string _workingDirectory;
    private readonly IAgentWorkspaceDirectory? _workspaceDirectory;
    private readonly FileSystemToolOptions _options;

    /// <summary>Creates the tools over the working directory, or the agent workspace when one is given.</summary>
    /// <param name="workingDirectory">The directory the tools work in when a call has no workspace session.</param>
    /// <param name="workspaceDirectory">The per-session workspace; when given, each call works in its own session directory.</param>
    /// <param name="options">The per-file limit and the workspace quota; <see cref="FileSystemToolOptions"/> defaults when <see langword="null"/>.</param>
    public FileSystemTools(
        string? workingDirectory = null,
        IAgentWorkspaceDirectory? workspaceDirectory = null,
        FileSystemToolOptions? options = null)
    {
        _workingDirectory = Path.GetFullPath(workingDirectory ?? Directory.GetCurrentDirectory());
        _workspaceDirectory = workspaceDirectory;
        _options = options ?? new FileSystemToolOptions();
    }

    private string ResolveWorkingDirectory(ToolInvocationContext? context)
        => AgentWorkspacePaths.Resolve(_workspaceDirectory, _workingDirectory, context);

    private string GetValidatedPath(
        string relativePath,
        ToolInvocationContext? context = null)
    {
        var workingDirectory = ResolveWorkingDirectory(context);
        var combinedPath = Path.Combine(workingDirectory, relativePath);
        var fullPath = Path.GetFullPath(combinedPath);

        // A prefix-only check (fullPath.StartsWith(_workingDirectory)) would
        // wrongly accept a sibling directory whose name happens to share the
        // same prefix (e.g. working dir "sandbox" vs target "sandbox-evil").
        // Comparing the relative path catches that: it starts with ".." only
        // when fullPath falls outside _workingDirectory.
        var relativeToRoot = Path.GetRelativePath(workingDirectory, fullPath);
        if (relativeToRoot.StartsWith("..", StringComparison.Ordinal)
            || Path.IsPathRooted(relativeToRoot))
        {
            throw new SecurityException($"Access denied: Path '{relativePath}' is outside the working directory.");
        }

        EnsureNoReparsePointEscape(workingDirectory, fullPath);

        return fullPath;
    }

    /// <summary>
    /// The path of a file the call is going to change. A long chat message is saved in the session's <c>chat-input</c> folder and is
    /// the user's record of what they sent, so every tool that writes, deletes or moves refuses a path under it (reads, grep and
    /// find stay allowed).
    /// </summary>
    private string GetValidatedWritePath(string relativePath, ToolInvocationContext? context = null)
    {
        var fullPath = GetValidatedPath(relativePath, context);
        if (_workspaceDirectory is not null && context is not null)
        {
            var relative = Path.GetRelativePath(ResolveWorkingDirectory(context), fullPath).Replace('\\', '/');
            var first = relative.Split('/', 2)[0];
            if (first.Equals(Lari.AI.Runtime.Conversations.LargeInput.LocalLargeInputStore.AgentDirectory, StringComparison.OrdinalIgnoreCase))
            {
                throw new SecurityException(
                    $"Access denied: '{relativePath}' is a saved chat message and is read-only. Write your own file somewhere else.");
            }
        }

        return fullPath;
    }

    private static void EnsureNoReparsePointEscape(string workingDirectory, string fullPath)
    {
        var current = fullPath;
        while (!string.IsNullOrEmpty(current))
        {
            if (PathEquals(current, workingDirectory))
            {
                var rootInfo = new DirectoryInfo(current);
                if (rootInfo.Exists && rootInfo.Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    throw new SecurityException(
                        "Access denied: the workspace root cannot be a symbolic link or junction.");
                }

                return;
            }

            FileSystemInfo info = Directory.Exists(current)
                ? new DirectoryInfo(current)
                : new FileInfo(current);
            if (info.Exists && info.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                throw new SecurityException(
                    "Access denied: symbolic links and junctions are not allowed in the workspace path.");
            }

            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || PathEquals(parent, current))
            {
                break;
            }

            current = parent;
        }

        throw new SecurityException("Access denied: the requested path is not inside the workspace.");
    }

    private static bool PathEquals(string left, string right)
        => string.Equals(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)),
            StringComparison.OrdinalIgnoreCase);

    /// <summary>True when the path points into the folder where oversized tool output is saved.</summary>
    private static bool IsSavedToolOutput(string filePath)
        => filePath.Replace('\\', '/').Contains(".lari-temp/tool-output/", StringComparison.OrdinalIgnoreCase);

    /// <summary>The <c>read_file</c> tool: reads a text file, up to 150 lines unless a range is given.</summary>
    [Description("Read a file with optional line range. Without endLine it reads up to 150 lines from startLine and says how many lines remain. Set startLine and endLine to read specific sections (1-indexed, up to 2000 lines).")]
    [LariTool("read_file", Risk = ToolRisk.ReadOnly, Annotation = "Reading file ${filePath}",
        RequiredPermissions = [LariPermissions.ToolsExecute])]
    public async Task<string> ReadFileAsync(
        [Description("The relative path of the file to read.")] string filePath,
        [Description("The 1-indexed line number to start reading from.")] int startLine = 1,
        [Description("The 1-indexed line number to end reading at (inclusive). Omit it to read up to 150 lines.")] int endLine = 0,
        CancellationToken cancellationToken = default,
        ToolInvocationContext? context = null)
    {
        try
        {
            var fullPath = GetValidatedPath(filePath, context);
            if (!File.Exists(fullPath))
            {
                throw new ToolExecutionException(
                    ToolErrorCodes.NotFound,
                    IsSavedToolOutput(filePath)
                        ? $"Error: the saved tool output at {filePath} has expired or is not on this server. Call the tool that produced it again."
                        : $"Error: File not found at {filePath}");
            }

            int start = Math.Max(1, startLine) - 1;
            // Without an end the read is capped at 150 lines, so with its header and trailer the result stays under the 200-line
            // inline limit; a longer default was always replaced by "saved to a file" and could never be read in one call.
            var defaultRange = endLine <= 0;
            int requestedEnd = defaultRange ? start + DefaultReadLines : Math.Max(1, endLine);
            const int maxLinesPerRead = 2_000;
            if (requestedEnd - start > maxLinesPerRead)
            {
                throw new ToolExecutionException(ToolErrorCodes.InvalidArguments, $"Error: the requested range is larger than {maxLinesPerRead} lines. Use smaller ranges.");
            }

            var selected = new List<(int Number, string Text)>();
            var totalLines = 0;
            using var stream = new FileStream(
                fullPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite,
                bufferSize: 81920,
                options: FileOptions.Asynchronous | FileOptions.SequentialScan);
            using var reader = new StreamReader(stream, Encoding.UTF8, true);
            while (await reader.ReadLineAsync(cancellationToken) is { } line)
            {
                totalLines++;
                if (totalLines > start && totalLines <= requestedEnd)
                {
                    selected.Add((totalLines, line));
                }
            }

            if (totalLines == 0) return "(Empty file)";
            if (start >= totalLines)
                throw new ToolExecutionException(ToolErrorCodes.InvalidArguments, $"Error: startLine {startLine} is beyond file length {totalLines}");

            var actualEnd = Math.Min(totalLines, requestedEnd);
            if (actualEnd < start + 1)
                throw new ToolExecutionException(ToolErrorCodes.InvalidArguments, $"Error: endLine {endLine} is before startLine {startLine}.");

            var lineNumberWidth = actualEnd.ToString(CultureInfo.InvariantCulture).Length;

            var result = new StringBuilder();
            result.AppendLine($"--- Reading {filePath} (Lines {start + 1}-{actualEnd} of {totalLines}) ---");

            foreach (var (number, text) in selected)
            {
                var lineNumber = number.ToString(CultureInfo.InvariantCulture)
                    .PadLeft(lineNumberWidth);
                result.AppendLine($"{lineNumber} | {CutLine(text)}");
            }

            if (actualEnd < totalLines)
            {
                result.AppendLine(defaultRange
                    ? $"... (file has {totalLines} lines; call read_file with startLine and endLine for more)"
                    : $"... ({totalLines - actualEnd} more lines omitted)");
            }

            return result.ToString();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (SecurityException ex)
        {
            throw new ToolExecutionException(ToolErrorCodes.AccessDenied, $"Error: {Scrub(ex.Message, context)}");
        }
        catch (Exception ex) when (ex is not ToolExecutionException and not OperationCanceledException)
        {
            throw new ToolExecutionException(ToolErrorCodes.ToolError, $"Error reading file: {Scrub(ex.Message, context)}");
        }
    }

    /// <summary>The <c>write_file</c> tool: writes the full content of a file.</summary>
    [Description("Write or overwrite a file with the specified content.")]
    [LariTool("write_file", Annotation = "Writing file ${filePath}",
        Risk = ToolRisk.Write,
        RequiredPermissions = new[] { LariPermissions.ToolsExecute, LariPermissions.ToolsFilesWrite })]
    public async Task<string> WriteFileAsync(
        [Description("The relative path of the file to write.")] string filePath,
        [Description("The full content to write to the file.")] string content,
        CancellationToken cancellationToken = default,
        ToolInvocationContext? context = null)
    {
        try
        {
            var fullPath = GetValidatedWritePath(filePath, context);
            var encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
            EnsureWithinLimits(fullPath, filePath, encoding.GetByteCount(content), context);
            var directory = Path.GetDirectoryName(fullPath);

            if (directory != null && !Directory.Exists(directory))
            {
                Directory.CreateDirectory(directory);
            }

            await WriteAtomicallyAsync(fullPath, content, encoding, cancellationToken);
            return $"Successfully wrote '{GetDisplayPath(fullPath, context)}' "
                + $"({Encoding.UTF8.GetByteCount(content)} bytes, {ToolResponseLimits.CountLogicalLines(content)} lines).";
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (SecurityException ex)
        {
            throw new ToolExecutionException(ToolErrorCodes.AccessDenied, $"Error: {Scrub(ex.Message, context)}");
        }
        catch (Exception ex) when (ex is not ToolExecutionException and not OperationCanceledException)
        {
            throw new ToolExecutionException(ToolErrorCodes.ToolError, $"Error writing file: {Scrub(ex.Message, context)}");
        }
    }

    /// <summary>The <c>grep_search</c> tool: searches text files for a pattern.</summary>
    [Description("Search for a pattern in text files within the working directory. Supports a relative file path or glob such as src/**/*.cs.")]
    [LariTool("grep_search", Annotation = "Searching files for ${pattern}", Risk = ToolRisk.ReadOnly,
        RequiredPermissions = [LariPermissions.ToolsExecute])]
    public async Task<string> GrepSearchAsync(
        [Description("The search pattern (regex supported).")]
        string pattern,
        [Description("Relative path or glob pattern to search in (e.g. 'src/**/*.cs').")]
        string includePattern = "*.*",
        [Description("Whether to treat the pattern as a regular expression.")]
        bool isRegex = false,
        CancellationToken cancellationToken = default,
        ToolInvocationContext? context = null)
    {
        try
        {
            var files = EnumerateMatchingFiles(includePattern, context);
            var results = new StringBuilder();
            var matchCount = 0;
            var skippedFiles = 0;
            var limitReached = false;
            var workingDirectory = ResolveWorkingDirectory(context);

            foreach (var file in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var relativePath = Path.GetRelativePath(workingDirectory, file);
                var lineNumber = 0;
                try
                {
                    await using var stream = new FileStream(
                        file,
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.ReadWrite,
                        bufferSize: 81920,
                        options: FileOptions.Asynchronous | FileOptions.SequentialScan);
                    if (await LooksBinaryAsync(stream, cancellationToken))
                    {
                        continue;
                    }

                    using var reader = new StreamReader(stream, Encoding.UTF8, true);
                    while (await reader.ReadLineAsync(cancellationToken) is { } line)
                    {
                        lineNumber++;
                        if (Matches(line, pattern, isRegex))
                        {
                            if (matchCount >= MaxGrepMatches)
                            {
                                limitReached = true;
                                break;
                            }

                            results.AppendLine($"{relativePath} (Line {lineNumber}): {CutLine(line.Trim())}");
                            matchCount++;
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // One file that cannot be opened (locked, no permission) must not fail the whole search.
                    skippedFiles++;
                }

                if (limitReached) break;
            }

            if (matchCount == 0 && skippedFiles == 0) return "No matches found.";
            if (matchCount == 0) results.AppendLine("No matches found.");
            if (limitReached)
            {
                results.AppendLine($"... showing the first {MaxGrepMatches} matches; narrow the pattern or the include path to see the rest.");
            }

            if (skippedFiles > 0)
            {
                results.AppendLine($"... {skippedFiles} file(s) could not be read and were skipped.");
            }

            return results.ToString();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not ToolExecutionException and not OperationCanceledException)
        {
            throw new ToolExecutionException(ToolErrorCodes.ToolError, $"Error performing search: {Scrub(ex.Message, context)}");
        }
    }

    /// <summary>
    /// The <c>find_in_file</c> tool: finds text in one file and returns the matching line numbers with some context.
    /// </summary>
    [Description("Find text inside one file and return matching line numbers with a small amount of surrounding context.")]
    [LariTool("find_in_file", Annotation = "Searching ${filePath} for ${pattern}", Risk = ToolRisk.ReadOnly,
        RequiredPermissions = [LariPermissions.ToolsExecute])]
    public async Task<string> FindInFileAsync(
        [Description("The relative path of the file to search.")] string filePath,
        [Description("The text or regular expression to find.")] string pattern,
        [Description("Whether to treat the pattern as a regular expression.")] bool isRegex = false,
        [Description("Number of surrounding lines to include for each match.")] int contextLines = 2,
        [Description("Maximum number of matching lines to return.")] int maxMatches = 50,
        CancellationToken cancellationToken = default,
        ToolInvocationContext? context = null)
    {
        try
        {
            var fullPath = GetValidatedPath(filePath, context);
            if (!File.Exists(fullPath)) throw new ToolExecutionException(ToolErrorCodes.NotFound, $"Error: File not found at {filePath}");

            contextLines = Math.Clamp(contextLines, 0, 20);
            maxMatches = Math.Clamp(maxMatches, 1, 200);
            var selectedLines = new SortedDictionary<int, string>();
            var matchingLineNumbers = new HashSet<int>();
            var activeContextEnds = new List<int>();
            var recentLines = new Queue<(int Number, string Text)>();
            var totalLineCount = 0;
            var limitReached = false;
            await using (var stream = new FileStream(
                fullPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite,
                bufferSize: 81920,
                options: FileOptions.Asynchronous | FileOptions.SequentialScan))
            using (var reader = new StreamReader(stream, Encoding.UTF8, true))
            {
                while (await reader.ReadLineAsync(cancellationToken) is { } line)
                {
                    totalLineCount++;
                    foreach (var end in activeContextEnds)
                    {
                        if (totalLineCount <= end)
                        {
                            selectedLines[totalLineCount] = line;
                        }
                    }

                    if (Matches(line, pattern, isRegex))
                    {
                        if (matchingLineNumbers.Count < maxMatches)
                        {
                            matchingLineNumbers.Add(totalLineCount);
                            selectedLines[totalLineCount] = line;
                            activeContextEnds.Add(totalLineCount + contextLines);
                            foreach (var previous in recentLines)
                            {
                                selectedLines[previous.Number] = previous.Text;
                            }
                        }
                        else
                        {
                            limitReached = true;
                        }
                    }

                    activeContextEnds.RemoveAll(end => end < totalLineCount);
                    recentLines.Enqueue((totalLineCount, line));
                    while (recentLines.Count > contextLines)
                    {
                        recentLines.Dequeue();
                    }
                }
            }

            if (matchingLineNumbers.Count == 0) return "No matches found.";

            var result = new StringBuilder();
            result.AppendLine($"--- Search {filePath} ({totalLineCount} lines, {new FileInfo(fullPath).Length} bytes) ---");
            var lineNumberWidth = totalLineCount.ToString(CultureInfo.InvariantCulture).Length;
            foreach (var pair in selectedLines)
            {
                var marker = matchingLineNumbers.Contains(pair.Key) ? "*" : " ";
                result.AppendLine($"{marker}{pair.Key.ToString(CultureInfo.InvariantCulture).PadLeft(lineNumberWidth)} | {CutLine(pair.Value)}");
            }

            if (limitReached)
            {
                result.AppendLine($"... result limited to {maxMatches} matching lines; refine the search to continue.");
            }

            return result.ToString();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (SecurityException ex)
        {
            throw new ToolExecutionException(ToolErrorCodes.AccessDenied, $"Error: {Scrub(ex.Message, context)}");
        }
        catch (Exception ex) when (ex is not ToolExecutionException and not OperationCanceledException)
        {
            throw new ToolExecutionException(ToolErrorCodes.ToolError, $"Error searching file: {Scrub(ex.Message, context)}");
        }
    }

    /// <summary>The <c>get_file_info</c> tool: returns the byte size and line count of a text file.</summary>
    [Description("Get the byte size and logical line count of a text file.")]
    [LariTool("get_file_info", Annotation = "Checking file ${filePath}", Risk = ToolRisk.ReadOnly,
        RequiredPermissions = [LariPermissions.ToolsExecute])]
    public async Task<string> GetFileInfoAsync(
        [Description("The relative path of the file.")] string filePath,
        CancellationToken cancellationToken = default,
        ToolInvocationContext? context = null)
    {
        try
        {
            var fullPath = GetValidatedPath(filePath, context);
            if (!File.Exists(fullPath)) throw new ToolExecutionException(ToolErrorCodes.NotFound, $"Error: File not found at {filePath}");

            var lineCount = 0;
            await using var stream = new FileStream(
                fullPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite,
                bufferSize: 81920,
                options: FileOptions.Asynchronous | FileOptions.SequentialScan);
            using var reader = new StreamReader(stream, Encoding.UTF8, true);
            var stopped = false;
            while (await reader.ReadLineAsync(cancellationToken) is not null)
            {
                lineCount++;
                if (lineCount >= MaxCountedLines)
                {
                    stopped = true;
                    break;
                }
            }

            var lines = stopped ? $"more than {MaxCountedLines} (counting stopped)" : lineCount.ToString(CultureInfo.InvariantCulture);
            return $"File: {filePath}\nSize: {new FileInfo(fullPath).Length} bytes\nLines: {lines}";
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (SecurityException ex)
        {
            throw new ToolExecutionException(ToolErrorCodes.AccessDenied, $"Error: {Scrub(ex.Message, context)}");
        }
        catch (Exception ex) when (ex is not ToolExecutionException and not OperationCanceledException)
        {
            throw new ToolExecutionException(ToolErrorCodes.ToolError, $"Error reading file metadata: {Scrub(ex.Message, context)}");
        }
    }

    /// <summary>The <c>replace_text</c> tool: replaces an exact text in a file.</summary>
    [Description("Replace a block of text in a file. Requires exact context for safety.")]
    [LariTool("replace_text", Annotation = "Editing file ${filePath}",
        Risk = ToolRisk.Write,
        RequiredPermissions = new[] { LariPermissions.ToolsExecute, LariPermissions.ToolsFilesWrite })]
    public async Task<string> ReplaceTextAsync(
        [Description("The relative path of the file.")] string filePath,
        [Description("The exact text to find (include several lines of context).")] string oldText,
        [Description("The new text to replace it with.")] string newText,
        CancellationToken cancellationToken = default,
        ToolInvocationContext? context = null)
    {
        try
        {
            var fullPath = GetValidatedWritePath(filePath, context);
            if (!File.Exists(fullPath)) throw new ToolExecutionException(ToolErrorCodes.NotFound, $"Error: File not found at {filePath}");

            if (string.IsNullOrEmpty(oldText)) throw new ToolExecutionException(ToolErrorCodes.InvalidArguments, "Error: oldText must not be empty.");

            var size = new FileInfo(fullPath).Length;
            if (size > MaxReplaceFileBytes)
            {
                throw new ToolExecutionException(
                    ToolErrorCodes.InvalidArguments,
                    $"Error: the file is {size} bytes, over the {MaxReplaceFileBytes} byte limit of replace_text. Edit a smaller file or split it.");
            }

            string content;
            Encoding encoding;
            using (var reader = new StreamReader(fullPath, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), detectEncodingFromByteOrderMarks: true))
            {
                content = await reader.ReadToEndAsync(cancellationToken);
                // The encoding is known only after the first read; a byte order mark in the file keeps it in the rewrite.
                encoding = reader.CurrentEncoding is UTF8Encoding && HasUtf8Bom(fullPath)
                    ? new UTF8Encoding(encoderShouldEmitUTF8Identifier: true)
                    : reader.CurrentEncoding;
            }

            // Ordinal on purpose: the culture-sensitive IndexOf(string) ignores characters such as soft hyphens,
            // so it reported a match that the ordinal Replace below then never made, and the tool still said
            // "1 replacement".
            int index = content.IndexOf(oldText, StringComparison.Ordinal);
            if (index == -1) throw new ToolExecutionException(ToolErrorCodes.ToolError, "Error: Could not find exact matching text. Make sure whitespace and indentation match perfectly.");

            if (content.IndexOf(oldText, index + oldText.Length, StringComparison.Ordinal) != -1)
                throw new ToolExecutionException(ToolErrorCodes.ToolError, "Error: Multiple matches found for oldText. Please provide more context to ensure uniqueness.");

            var updatedContent = content.Replace(oldText, newText, StringComparison.Ordinal);
            EnsureWithinLimits(fullPath, filePath, encoding.GetByteCount(updatedContent), context);
            await WriteAtomicallyAsync(fullPath, updatedContent, encoding, cancellationToken);

            return $"Successfully updated '{GetDisplayPath(fullPath, context)}' (1 replacement).";
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (SecurityException ex)
        {
            throw new ToolExecutionException(ToolErrorCodes.AccessDenied, $"Error: {Scrub(ex.Message, context)}");
        }
        catch (Exception ex) when (ex is not ToolExecutionException and not OperationCanceledException)
        {
            throw new ToolExecutionException(ToolErrorCodes.ToolError, $"Error updating file: {Scrub(ex.Message, context)}");
        }
    }

    /// <summary>
    /// Refuses a write that leaves the file over <see cref="FileSystemToolOptions.MaxFileBytes"/> or takes the workspace session over
    /// <see cref="FileSystemToolOptions.MaxWorkspaceBytes"/>. The messages give the limit and the usage so the model can free space
    /// (delete_file) or write less.
    /// </summary>
    private void EnsureWithinLimits(string fullPath, string displayPath, long newBytes, ToolInvocationContext? context)
    {
        if (_options.MaxFileBytes > 0 && newBytes > _options.MaxFileBytes)
        {
            throw new ToolExecutionException(
                ToolErrorCodes.InvalidArguments,
                $"Error: '{displayPath}' would be {newBytes} bytes, over the limit of {_options.MaxFileBytes} bytes per file. Write less, or split the content into several files.");
        }

        var replaced = File.Exists(fullPath) ? new FileInfo(fullPath).Length : 0;
        if (_options.MaxWorkspaceBytes > 0)
        {
            EnsureWithinQuota("workspace", "session", ResolveWorkingDirectory(context), _options.MaxWorkspaceBytes, newBytes, replaced);
        }

        // A call without a workspace session has no tenant directory to measure.
        if (_options.MaxTenantBytes > 0 && _workspaceDirectory is not null && context is not null)
        {
            var tenantDirectory = _workspaceDirectory.GetTenantDirectory(context.TenantId)
                ?? throw new ToolExecutionException(
                    ToolErrorCodes.ToolError,
                    "Error: a tenant quota is configured and this workspace cannot measure the usage of a tenant.");
            EnsureWithinQuota("tenant", "tenant", tenantDirectory, _options.MaxTenantBytes, newBytes, replaced);
        }
    }

    private static void EnsureWithinQuota(string name, string scope, string directory, long limit, long newBytes, long replaced)
    {
        var used = MeasureWorkspaceBytes(directory);
        var refused = used - replaced + newBytes > limit;
        // The usage the write leaves behind: what the workspace holds afterwards, or holds now when the write is refused.
        LariDiagnostics.RecordWorkspaceUsage(scope, refused ? used : used - replaced + newBytes);
        if (refused)
        {
            throw new ToolExecutionException(
                ToolErrorCodes.ToolError,
                $"Error: the {name} quota of {limit} bytes would be exceeded: it holds {used} bytes and this write adds {newBytes - replaced}. Delete files you no longer need (delete_file) and try again.");
        }
    }

    private static long MeasureWorkspaceBytes(string workspaceDirectory)
    {
        if (!Directory.Exists(workspaceDirectory))
        {
            return 0;
        }

        var enumeration = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
        };
        long total = 0;
        foreach (var file in new DirectoryInfo(workspaceDirectory).EnumerateFiles("*", enumeration))
        {
            total += file.Length;
        }

        return total;
    }

    private static bool HasUtf8Bom(string path)
    {
        Span<byte> head = stackalloc byte[3];
        using var stream = File.OpenRead(path);
        return stream.Read(head) == 3 && head[0] == 0xEF && head[1] == 0xBB && head[2] == 0xBF;
    }

    private async Task WriteAtomicallyAsync(
        string fullPath,
        string content,
        Encoding encoding,
        CancellationToken cancellationToken)
    {
        var temporaryPath = $"{fullPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            await File.WriteAllTextAsync(temporaryPath, content, encoding, cancellationToken);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(temporaryPath, File.GetUnixFileMode(fullPath));
            }

            File.Move(temporaryPath, fullPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }
        }
    }

    /// <summary>
    /// Makes an exception message safe for the model and the run trace: the absolute workspace root (it holds the tenant and
    /// user directory names) is removed, so a path reads relative to the workspace.
    /// </summary>
    internal string Scrub(string message, ToolInvocationContext? context)
    {
        foreach (var root in new[] { ResolveWorkingDirectory(context), _workingDirectory }
                     .Select(Path.TrimEndingDirectorySeparator)
                     .Where(root => root.Length > 0)
                     .Distinct(StringComparer.OrdinalIgnoreCase)
                     .OrderByDescending(root => root.Length))
        {
            foreach (var form in new[] { root, root.Replace('\\', '/'), root.Replace('/', '\\') }.Distinct())
            {
                foreach (var separator in new[] { "/", "\\" })
                {
                    message = message.Replace(form + separator, string.Empty, StringComparison.OrdinalIgnoreCase);
                }

                message = message.Replace(form, ".", StringComparison.OrdinalIgnoreCase);
            }
        }

        return message;
    }

    private string GetDisplayPath(string fullPath, ToolInvocationContext? context = null)
        => Path.GetRelativePath(ResolveWorkingDirectory(context), fullPath)
            .Replace(Path.DirectorySeparatorChar, '/');

    private IEnumerable<string> EnumerateMatchingFiles(
        string includePattern,
        ToolInvocationContext? context = null)
    {
        var workingDirectory = ResolveWorkingDirectory(context);
        // A pattern is relative to the working directory. One that names a root or climbs out of it is refused like the tools that take a path,
        // instead of being searched inside the workspace and answering "no matches" about a place it never looked at.
        var rawPattern = (includePattern ?? "*.*").Replace('\\', '/');
        if (rawPattern.StartsWith('/') || rawPattern.StartsWith('~') || rawPattern.Contains(':')
            || rawPattern.Split('/').Any(segment => segment == ".."))
        {
            throw new SecurityException($"Access denied: Path '{includePattern}' is outside the working directory.");
        }

        var normalizedPattern = rawPattern;
        if (string.IsNullOrWhiteSpace(normalizedPattern))
        {
            normalizedPattern = "*.*";
        }

        // Symbolic links and junctions are skipped, both as files and as directories to recurse into. Without
        // this, a link inside the workspace would let a search read files outside it, which the path checks
        // applied by the other tools would refuse.
        var enumeration = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
        };

        // Hidden and temporary folders are skipped, except one the pattern names itself (for example ".notes/**" or the saved
        // chat messages folder), so an explicit request still reaches it.
        var namedSegments = normalizedPattern.Split('/')
            .Where(segment => segment.Length > 0 && segment.IndexOfAny(['*', '?']) < 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var file in Directory.EnumerateFiles(workingDirectory, "*", enumeration))
        {
            var relativePath = Path.GetRelativePath(workingDirectory, file)
                .Replace(Path.DirectorySeparatorChar, '/');
            var segments = relativePath.Split('/');
            if (segments[..^1].Any(segment => IsSkippedDirectory(segment) && !namedSegments.Contains(segment))
                || segments[^1].EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) && !namedSegments.Contains(segments[^1]))
            {
                continue;
            }

            if (GlobMatches(relativePath, normalizedPattern))
            {
                yield return file;
            }
        }
    }

    private static bool IsSkippedDirectory(string name)
        => name.StartsWith('.') || SkippedDirectoryNames.Contains(name);

    /// <summary>True when the first bytes hold a NUL, which text in any common encoding of a search never does.</summary>
    private static async Task<bool> LooksBinaryAsync(FileStream stream, CancellationToken cancellationToken)
    {
        var buffer = new byte[BinarySniffBytes];
        var read = await stream.ReadAsync(buffer.AsMemory(), cancellationToken);
        stream.Position = 0;
        if (read >= 2 && ((buffer[0] == 0xFF && buffer[1] == 0xFE) || (buffer[0] == 0xFE && buffer[1] == 0xFF)))
        {
            return false;
        }

        return buffer.AsSpan(0, read).Contains((byte)0);
    }

    private string CutLine(string line)
    {
        var limit = _options.MaxLineCharacters;
        return limit <= 0 || line.Length <= limit
            ? line
            : $"{line[..limit]}... [line cut: {line.Length} characters, limit {limit}]";
    }

    private static bool GlobMatches(string relativePath, string pattern)
    {
        if (!pattern.Contains('/', StringComparison.Ordinal)
            && !pattern.Contains('*', StringComparison.Ordinal)
            && !pattern.Contains('?', StringComparison.Ordinal))
        {
            return string.Equals(
                Path.GetFileName(relativePath),
                pattern,
                StringComparison.OrdinalIgnoreCase);
        }

        var regexPattern = Regex.Escape(pattern)
            .Replace("\\*\\*/", "(?:.*/)?", StringComparison.Ordinal)
            .Replace("\\*\\*", ".*", StringComparison.Ordinal)
            .Replace("\\*", "[^/]*", StringComparison.Ordinal)
            .Replace("\\?", "[^/]", StringComparison.Ordinal);
        return Regex.IsMatch(
            relativePath,
            $"^{regexPattern}$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            TimeSpan.FromSeconds(1));
    }

    private static bool Matches(string line, string pattern, bool isRegex)
    {
        if (!isRegex)
        {
            return line.Contains(pattern, StringComparison.OrdinalIgnoreCase);
        }

        return Regex.IsMatch(
            line,
            pattern,
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            TimeSpan.FromSeconds(1));
    }

    /// <summary>The <c>list_directory</c> tool: lists the files and directories of a path.</summary>
    [Description("List files and directories in a given path.")]
    [LariTool("list_directory", Annotation = "Listing folder ${path}", Risk = ToolRisk.ReadOnly,
        RequiredPermissions = [LariPermissions.ToolsExecute])]
    public string ListDirectory(
        [Description("The relative path to list.")] string path = ".",
        ToolInvocationContext? context = null)
    {
        try
        {
            var fullPath = GetValidatedPath(path, context);
            if (!Directory.Exists(fullPath)) throw new ToolExecutionException(ToolErrorCodes.NotFound, $"Error: Directory not found at {path}");

            var result = new StringBuilder();
            result.AppendLine($"--- Listing directory: {path} ---");

            var listed = 0;
            foreach (var entry in Directory.EnumerateFileSystemEntries(fullPath))
            {
                if (listed >= MaxListedEntries)
                {
                    result.AppendLine($"... listing stopped after {MaxListedEntries} entries; the folder holds more. Use grep_search or a deeper path to find a specific file.");
                    break;
                }

                var isDir = Directory.Exists(entry);
                result.AppendLine($"{(isDir ? "[DIR]" : "     ")} {Path.GetFileName(entry)}");
                listed++;
            }

            return result.ToString();
        }
        catch (SecurityException ex)
        {
            throw new ToolExecutionException(ToolErrorCodes.AccessDenied, $"Error: {Scrub(ex.Message, context)}");
        }
        catch (Exception ex) when (ex is not ToolExecutionException and not OperationCanceledException)
        {
            throw new ToolExecutionException(ToolErrorCodes.ToolError, $"Error listing directory: {Scrub(ex.Message, context)}");
        }
    }

    /// <summary>The <c>delete_file</c> tool: deletes a file.</summary>
    [Description("Delete a file.")]
    [LariTool("delete_file", Annotation = "Deleting file ${filePath}",
        Risk = ToolRisk.Destructive,
        RequiresApproval = true,
        RequiredPermissions = new[] { LariPermissions.ToolsPrivileged, LariPermissions.ToolsFilesManage })]
    public string DeleteFile(
        [Description("The relative path of the file to delete.")] string filePath,
        ToolInvocationContext? context = null)
    {
        try
        {
            var fullPath = GetValidatedWritePath(filePath, context);
            if (!File.Exists(fullPath)) throw new ToolExecutionException(ToolErrorCodes.NotFound, $"Error: File not found at {filePath}");

            File.Delete(fullPath);
            return $"Successfully deleted {filePath}";
        }
        catch (SecurityException ex)
        {
            throw new ToolExecutionException(ToolErrorCodes.AccessDenied, $"Error: {Scrub(ex.Message, context)}");
        }
        catch (Exception ex) when (ex is not ToolExecutionException and not OperationCanceledException)
        {
            throw new ToolExecutionException(ToolErrorCodes.ToolError, $"Error deleting file: {Scrub(ex.Message, context)}");
        }
    }

    /// <summary>The <c>move</c> tool: moves a file or directory.</summary>
    [Description("Move or rename a file or directory.")]
    [LariTool("move", Annotation = "Moving ${sourcePath} to ${destinationPath}",
        Risk = ToolRisk.Write,
        RequiresApproval = true,
        RequiredPermissions = new[] { LariPermissions.ToolsPrivileged, LariPermissions.ToolsFilesManage })]
    public string Move(
        [Description("The source relative path.")] string sourcePath,
        [Description("The destination relative path.")] string destinationPath,
        ToolInvocationContext? context = null)
    {
        try
        {
            var fullSource = GetValidatedWritePath(sourcePath, context);
            var fullDest = GetValidatedWritePath(destinationPath, context);

            if (File.Exists(fullSource))
            {
                File.Move(fullSource, fullDest);
                return $"Successfully moved file from {sourcePath} to {destinationPath}";
            }
            else if (Directory.Exists(fullSource))
            {
                Directory.Move(fullSource, fullDest);
                return $"Successfully moved directory from {sourcePath} to {destinationPath}";
            }
            else
            {
                throw new ToolExecutionException(ToolErrorCodes.NotFound, $"Error: Source path {sourcePath} not found.");
            }
        }
        catch (SecurityException ex)
        {
            throw new ToolExecutionException(ToolErrorCodes.AccessDenied, $"Error: {Scrub(ex.Message, context)}");
        }
        catch (Exception ex) when (ex is not ToolExecutionException and not OperationCanceledException)
        {
            throw new ToolExecutionException(ToolErrorCodes.ToolError, $"Error moving/renaming: {Scrub(ex.Message, context)}");
        }
    }
}
