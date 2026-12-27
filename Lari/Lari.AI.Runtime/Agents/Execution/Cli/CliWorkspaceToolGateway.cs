using Lari.AI.Core.Agents.Ports;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Tools.Domain;

namespace Lari.AI.Runtime.Agents.Execution.Cli;

/// <summary>
/// Typed operations on the attempt's private workspace, offered to a CLI through the tool bridge instead of the CLI's own
/// shell and editors (which stay denied). Every call is validated before anything happens: paths are resolved inside the
/// workspace without links, sizes are bounded, and commands come from an operator allowlist with fixed arguments. Operations
/// that change anything need a durable approval unless the profile says otherwise. The host's own tools pass through unchanged.
/// The operations require <c>lari.tools.execute</c>, asked of the inner gateway (<see cref="ICliWorkspaceAccess"/>); without it
/// they are neither listed nor run. <c>write_file</c> and <c>run_command</c> also require <c>lari.tools.files.write</c>, like the
/// built-in tool that writes files: a command writes whatever its program writes.
/// </summary>
public sealed class CliWorkspaceToolGateway : IAgentToolGateway
{
    /// <summary>Prefix of the workspace tool names.</summary>
    public const string Prefix = "workspace_";
    /// <summary>
    /// The operations offered: <c>read_file</c>, <c>list_dir</c>, <c>write_file</c> and <c>run_command</c>.
    /// </summary>
    public static readonly string[] Operations = ["read_file", "list_dir", "write_file", "run_command"];

    private static readonly string[] Required = [LariPermissions.ToolsExecute];
    private static readonly string[] WriteRequired = [LariPermissions.ToolsExecute, LariPermissions.ToolsFilesWrite];

    private readonly IAgentToolGateway? _inner;
    private readonly string _root;
    private readonly CliWorkspaceOptions _options;
    private readonly ICliApprovalStore? _approvals;
    private readonly string _tenant;
    private readonly string _user;
    private readonly string _session;
    private readonly string _approvalScope;
    private readonly AgentExecutionUsage? _usage;
    private readonly Guid? _runId;
    private static readonly TimeSpan PipeDrainGrace = TimeSpan.FromSeconds(2);
    private long _written;
    private readonly bool _artifactsEnabled;

    /// <param name="usage">The attempt's usage object. When given, an operation that needs approval pauses the attempt through it.</param>
    /// <param name="runId">The run the attempt belongs to, stored on the approval so a decision can resume it.</param>
    public CliWorkspaceToolGateway(
        IAgentToolGateway? inner, string workspace, CliWorkspaceOptions options, ICliApprovalStore? approvals,
        string tenantId, string userId, string sessionKey, string approvalScope,
        AgentExecutionUsage? usage = null, Guid? runId = null, bool artifactsEnabled = false)
    {
        _artifactsEnabled = artifactsEnabled;
        _usage = usage;
        _runId = runId;
        _inner = inner;
        _root = Path.GetFullPath(workspace).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        _options = options;
        _approvals = approvals;
        _tenant = tenantId;
        _user = userId;
        _session = sessionKey;
        _approvalScope = approvalScope;
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<ToolDescriptor>> ListAsync(CancellationToken cancellationToken)
    {
        var tools = _inner is null ? [] : (await _inner.ListAsync(cancellationToken)).ToList();
        if (!await IsAllowedAsync(_inner, cancellationToken)) return tools;
        var path = new ToolParameterDescriptor("path", "Path relative to the workspace.", "string", true);
        tools.Add(new ToolDescriptor(Prefix + "read_file", "Reads a text file in the workspace.", [path]) { Annotation = "Reading file ${path}", RequiredPermissions = Required });
        tools.Add(new ToolDescriptor(Prefix + "list_dir", "Lists a directory in the workspace.",
            [new ToolParameterDescriptor("path", "Directory relative to the workspace; empty for the root.", "string", false)]) { Annotation = "Listing folder ${path}", RequiredPermissions = Required });
        if (!await CanWriteAsync(_inner, cancellationToken)) return tools;
        tools.Add(new ToolDescriptor(Prefix + "write_file", "Writes a text file in the workspace.",
            [path, new ToolParameterDescriptor("content", "The full file content.", "string", true)]) { Annotation = "Writing file ${path}", RequiredPermissions = WriteRequired });
        if (_options.Commands.Count > 0)
            tools.Add(new ToolDescriptor(Prefix + "run_command",
                "Runs one allowlisted command: " + string.Join(", ", _options.Commands.Select(c => c.Name)) + ".",
                [new ToolParameterDescriptor("name", "The allowlisted command name.", "string", true),
                 new ToolParameterDescriptor("args", "Extra arguments, only where the command allows them.", "array", false)]) { Annotation = "Running command ${name}", RequiredPermissions = WriteRequired });
        return tools;
    }

    /// <inheritdoc />
    public async ValueTask<AgentToolCallOutcome> CallAsync(string toolName, string argumentsJson, CancellationToken cancellationToken)
    {
        if (!toolName.StartsWith(Prefix, StringComparison.Ordinal))
            return _inner is null
                ? new AgentToolCallOutcome("ws-" + Guid.NewGuid().ToString("N"), toolName, $"Tool '{toolName}' is not available for this run.", true)
                : await _inner.CallAsync(toolName, argumentsJson, cancellationToken);

        var callId = "ws-" + Guid.NewGuid().ToString("N");
        var observer = _inner as ICliToolCallObserver;
        string? summary = null;
        AgentToolCallOutcome outcome;
        if (observer is not null && !observer.TryAdmit())
            outcome = new AgentToolCallOutcome(callId, toolName, "The tool call limit for this run was reached.", true);
        else if (!await (NeedsFileWrite(toolName) ? CanWriteAsync(_inner, cancellationToken) : IsAllowedAsync(_inner, cancellationToken)))
            outcome = new AgentToolCallOutcome(callId, toolName, $"Tool '{toolName}' is not available for this run.", true);
        else
            (outcome, summary) = await ExecuteWorkspaceAsync(callId, toolName, toolName[Prefix.Length..], argumentsJson, cancellationToken);
        // The run learns what was done (a summary such as "write notes.txt (12 bytes)"), never the content or the arguments.
        observer?.Record(callId, toolName, outcome.IsError ? outcome.Text : summary ?? toolName[Prefix.Length..], outcome.IsError);
        return outcome;
    }

    /// <summary>Whether the run's user may use the workspace operations; false when the inner gateway cannot tell.</summary>
    internal static ValueTask<bool> IsAllowedAsync(IAgentToolGateway? inner, CancellationToken cancellationToken) =>
        HoldsAsync(inner, Required, cancellationToken);

    private static bool NeedsFileWrite(string toolName) => toolName is Prefix + "write_file" or Prefix + "run_command";

    /// <summary>Whether the run's user may also write files and run commands in the workspace.</summary>
    internal static ValueTask<bool> CanWriteAsync(IAgentToolGateway? inner, CancellationToken cancellationToken) =>
        HoldsAsync(inner, WriteRequired, cancellationToken);

    private static async ValueTask<bool> HoldsAsync(IAgentToolGateway? inner, string[] permissions, CancellationToken cancellationToken) =>
        inner is ICliWorkspaceAccess access
        && await access.CanUseAsync(
            new ToolDescriptor(Prefix + "access", "The workspace operations.", []) { RequiredPermissions = permissions }, cancellationToken);

    private async Task<(AgentToolCallOutcome Outcome, string? Summary)> ExecuteWorkspaceAsync(
        string callId, string toolName, string operation, string argumentsJson, CancellationToken cancellationToken)
    {
        string? summary = null;
        (AgentToolCallOutcome, string?) Outcome(string text, bool error) => (new AgentToolCallOutcome(callId, toolName, text, error), summary);
        if (Array.IndexOf(Operations, operation) < 0 || (operation == "run_command" && _options.Commands.Count == 0))
            return Outcome($"Tool '{toolName}' is not available for this run.", true);

        JsonElement args;
        try
        {
            using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return Outcome("Tool arguments must be a JSON object.", true);
            args = document.RootElement.Clone();
        }
        catch (JsonException) { return Outcome("Tool arguments are not valid JSON.", true); }

        try
        {
            // 1. Validate everything before any approval is requested or any effect happens.
            var plan = operation switch
            {
                "read_file" => PlanRead(args),
                "list_dir" => PlanList(args),
                "write_file" => PlanWrite(args),
                _ => PlanRun(args)
            };
            summary = plan.Summary;

            // 2. Operations that change anything need a human decision, consumed exactly once.
            if (_options.ApprovalRequired.Contains(operation))
            {
                if (_approvals is null)
                    return Outcome("This operation needs an approval and approvals are not available, so it was not run.", true);
                if (string.IsNullOrWhiteSpace(_session))
                    return Outcome("This operation needs an approval, which needs a chat session, so it was not run.", true);
                var hash = Hash(operation, plan.Canonical);
                if (!await _approvals.TryConsumeAsync(_tenant, _user, _session, operation, hash, cancellationToken))
                {
                    var request = await _approvals.RequestAsync(_tenant, _user, _session, operation, hash, plan.ApprovalSummary ?? plan.Summary,
                        TimeSpan.FromMinutes(Math.Max(1, _options.ApprovalMinutes)), cancellationToken, _runId);
                    // The attempt cannot wait for a person: it ends here and the run waits in WaitingForApproval (the first
                    // request of an attempt wins). Without a usage object (a host that wires the gateway itself) the CLI is
                    // told, as before.
                    if (_usage is not null && request.State == CliApprovalState.Pending)
                        _usage.RequestPause(request.Id, Prefix + operation, plan.Summary);
                    return Outcome(
                        $"Approval required (id {request.Id}, {request.State.ToString().ToLowerInvariant()}). The operation was not run. "
                        + "Tell the user a reviewer must approve it, then repeat the identical request.", true);
                }
            }

            // 3. Run it.
            return Outcome(await plan.Execute(cancellationToken), false);
        }
        catch (WorkspaceException ex)
        {
            return Outcome(ex.Message, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            // After an approval was consumed the effect may have partly happened, so the approval is not restored. The text
            // is fixed: the exception message carries host paths.
            return Outcome("The operation failed because of a file system error.", true);
        }
    }

    /// <summary>
    /// Largest file content, in characters, that an approval request carries in full. The reviewer then sees what would be written, and the
    /// resumed attempt is told the exact content, so it can repeat the identical request the approval is bound to.
    /// </summary>
    internal const int MaxApprovalContentCharacters = 8000;

    private sealed record Plan(string Canonical, string Summary, Func<CancellationToken, Task<string>> Execute, string? ApprovalSummary = null);

    private sealed class WorkspaceException(string message) : Exception(message);

    /// <summary>
    /// The approval key. The scope (the profile and its revision) is part of it, so an approval given under one profile or
    /// revision is not consumed by another, where the same command name can mean a different executable.
    /// </summary>
    private string Hash(string operation, string canonical) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(_approvalScope + "\n" + operation + "\n" + canonical)));

    // --- paths -----------------------------------------------------------------------------------------------

    private string Resolve(string? relative, bool allowRoot)
    {
        relative ??= string.Empty;
        if (relative.Length == 0 || relative == ".")
            return allowRoot ? _root : throw new WorkspaceException("A path is required.");
        if (relative.Length > 512 || relative.Contains('\0') || Path.IsPathRooted(relative) || relative.StartsWith('~'))
            throw new WorkspaceException("The path must be relative to the workspace.");
        // One portable rule on every OS: forward slashes only, and no drive or stream syntax.
        if (relative.Contains('\\') || relative.Contains(':'))
            throw new WorkspaceException("The path must use forward slashes and no drive or stream syntax.");
        var segments = relative.Split('/');
        if (segments.Any(s => s == ".."))
            throw new WorkspaceException("The path must stay inside the workspace.");

        var full = Path.GetFullPath(Path.Combine(_root, relative));
        if (!full.StartsWith(_root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new WorkspaceException("The path must stay inside the workspace.");

        // No component may be a link, so a link planted by earlier writes cannot lead outside the workspace.
        var current = _root;
        foreach (var segment in full[(_root.Length + 1)..].Split(Path.DirectorySeparatorChar))
        {
            current = Path.Combine(current, segment);
            var info = new FileInfo(current);
            if (info.Exists || Directory.Exists(current))
                if (info.LinkTarget is not null || info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    throw new WorkspaceException("Links are not allowed in the workspace.");
        }
        return full;
    }

    /// <summary>The workspace-relative path with forward slashes on every OS, the same form <see cref="Resolve"/> accepts.</summary>
    private string Rel(string path) => Path.GetRelativePath(_root, path).Replace(Path.DirectorySeparatorChar, '/');

    private static string? String(JsonElement args, string name) =>
        args.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private Plan PlanRead(JsonElement args)
    {
        var path = Resolve(String(args, "path"), allowRoot: false);
        var relative = Rel(path);
        return new Plan(relative, $"read {relative}", _ =>
        {
            var info = new FileInfo(path);
            if (!info.Exists) throw new WorkspaceException("The file does not exist.");
            if (info.Length > _options.MaxFileBytes) throw new WorkspaceException("The file is larger than the allowed size.");
            return Task.FromResult(File.ReadAllText(path));
        });
    }

    private Plan PlanList(JsonElement args)
    {
        var path = Resolve(String(args, "path"), allowRoot: true);
        var relative = Rel(path);
        return new Plan(relative, $"list {relative}", _ =>
        {
            if (!Directory.Exists(path)) throw new WorkspaceException("The directory does not exist.");
            var all = Directory.EnumerateFileSystemEntries(path)
                .Select(entry => Path.GetFileName(entry) + (Directory.Exists(entry) ? "/" : string.Empty))
                .Order(StringComparer.Ordinal).ToArray();
            var listing = string.Join('\n', all.Take(_options.MaxListEntries));
            return Task.FromResult(all.Length > _options.MaxListEntries
                ? $"{listing}\n... {all.Length - _options.MaxListEntries} more entries not listed ({all.Length} in total; list a subdirectory to see them)"
                : listing);
        });
    }

    private Plan PlanWrite(JsonElement args)
    {
        var path = Resolve(String(args, "path"), allowRoot: false);
        var content = String(args, "content") ?? throw new WorkspaceException("Content is required.");
        var bytes = Encoding.UTF8.GetByteCount(content);
        if (bytes > _options.MaxFileBytes) throw new WorkspaceException("The content is larger than the allowed size.");
        var relative = Rel(path);
        // Case-insensitive on every system: on Windows and macOS "ATTACHMENTS" is the same directory.
        if (relative.StartsWith(CliAttachmentStager.Directory + "/", StringComparison.OrdinalIgnoreCase))
            throw new WorkspaceException("Attached files are read-only.");
        if (IsCliConfigurationPath(relative))
            throw new WorkspaceException("That path is reserved for the CLI's configuration.");
        // The directory whose files are collected as artifacts: only a profile that collects them may write there.
        if (relative.Equals(CliArtifactCollector.Directory, StringComparison.OrdinalIgnoreCase)
            || (!_artifactsEnabled && relative.StartsWith(CliArtifactCollector.Directory + "/", StringComparison.OrdinalIgnoreCase)))
            throw new WorkspaceException("That path is reserved.");
        // What can be decided without an effect is decided here, before any approval is consumed.
        for (var parent = Path.GetDirectoryName(path); parent is not null && parent.Length > _root.Length; parent = Path.GetDirectoryName(parent))
            if (File.Exists(parent)) throw new WorkspaceException("A parent of the path is a file.");
        if (Directory.Exists(path)) throw new WorkspaceException("The path is a directory.");
        var contentHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content)));
        var summary = $"write {relative} ({bytes} bytes)";
        var approvalSummary = content.Length <= MaxApprovalContentCharacters
            ? $"{summary} with exactly this content (repeat it character for character):\n{content}"
            : null;
        return new Plan(relative + "\n" + contentHash, summary, _ =>
        {
            if (Interlocked.Add(ref _written, bytes) > _options.MaxWrittenBytes)
                throw new WorkspaceException("The attempt wrote more than it is allowed to.");
            if (Directory.Exists(path)) throw new WorkspaceException("The path is a directory.");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            // The parent was created by this call: re-check that no link appeared in the chain.
            Resolve(relative, allowRoot: false);
            File.WriteAllText(path, content);
            return Task.FromResult($"Wrote {bytes} bytes to {relative}.");
        }, approvalSummary);
    }

    private static readonly string[] ReservedDirectories = [".claude", ".codex", ".opencode", ".git"];

    private static readonly string[] ReservedFiles =
        ["CLAUDE.md", "CLAUDE.local.md", "AGENTS.md", "opencode.json", "opencode.jsonc", ".mcp.json"];

    /// <summary>
    /// True for a path a CLI would load as project configuration or instructions (a later attempt in a kept workspace
    /// could run what a write planted there): a directory named like a CLI's, or a well-known instruction or settings file.
    /// </summary>
    private static bool IsCliConfigurationPath(string relative)
    {
        var segments = relative.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0) return false;
        return segments.Any(s => ReservedDirectories.Contains(s, StringComparer.OrdinalIgnoreCase))
            || ReservedFiles.Contains(segments[^1], StringComparer.OrdinalIgnoreCase);
    }

    private Plan PlanRun(JsonElement args)
    {
        var name = String(args, "name") ?? throw new WorkspaceException("A command name is required.");
        var command = _options.Commands.FirstOrDefault(c => c.Name == name)
            ?? throw new WorkspaceException("That command is not allowed.");
        var extra = new List<string>();
        if (args.TryGetProperty("args", out var list))
        {
            if (list.ValueKind != JsonValueKind.Array) throw new WorkspaceException("args must be an array of strings.");
            foreach (var item in list.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String) throw new WorkspaceException("args must be an array of strings.");
                extra.Add(item.GetString()!);
            }
        }
        if (extra.Count > 0)
        {
            if (string.IsNullOrEmpty(command.ArgumentPattern)) throw new WorkspaceException("This command takes no extra arguments.");
            if (extra.Count > command.MaxExtraArguments) throw new WorkspaceException("Too many arguments.");
            // \z, not $: $ also matches before a final line feed, so "ok\n" would pass a pattern written to accept "ok".
            var pattern = new Regex(@"\A(?:" + command.ArgumentPattern + @")\z", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
            foreach (var argument in extra)
                if (argument.Length > 256 || argument.Contains('\0') || argument.StartsWith('-') && !command.AllowOptions
                    || !pattern.IsMatch(argument)
                    || NamesAPathOutsideTheWorkspace(argument))
                    throw new WorkspaceException("An argument is not allowed for this command.");
        }

        var canonical = name + "\n" + command.Executable + "\n" + string.Join('\u001f', command.Arguments) + "\n" + string.Join('\u001f', extra);
        return new Plan(canonical, $"run {name} {string.Join(' ', extra)}".TrimEnd(), token => RunAsync(command, extra, token));
    }

    /// <summary>
    /// Whether an extra argument of an allowed command looks like a path that leaves the workspace: a rooted path in either style
    /// (<c>/x</c>, <c>\x</c>, <c>~</c>), a drive (<c>C:\x</c>, <c>C:/x</c>, <c>C:x</c>), a UNC or <c>//host</c> path, or a <c>..</c> segment. The operator's
    /// argument pattern is the primary control; this holds when the pattern is loose and the host is Windows.
    /// </summary>
    internal static bool NamesAPathOutsideTheWorkspace(string argument)
    {
        if (argument.StartsWith('/') || argument.StartsWith('\\') || argument.StartsWith('~'))
        {
            return true;
        }

        if (argument.Length >= 2 && char.IsAsciiLetter(argument[0]) && argument[1] == ':')
        {
            return true;
        }

        return Path.IsPathRooted(argument) || argument.Replace('\\', '/').Split('/').Contains("..");
    }

    private async Task<string> RunAsync(CliAllowedCommand command, List<string> extra, CancellationToken cancellationToken)
    {
        var info = new ProcessStartInfo(command.Executable)
        {
            WorkingDirectory = _root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var argument in command.Arguments.Concat(extra)) info.ArgumentList.Add(argument);
        info.Environment.Clear();
        info.Environment["HOME"] = _root;
        info.Environment["TMPDIR"] = _root;
        info.Environment["PATH"] = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;

        using var process = Process.Start(info) ?? throw new WorkspaceException("The command could not be started.");
        process.StandardInput.Close();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, _options.CommandTimeoutSeconds)));
        var output = new BoundedOutput(_options.MaxCommandOutputBytes);
        // The readers have their own token: a child that outlives the command and keeps the pipes open must not hold the call.
        using var pumping = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        async Task Pump(StreamReader reader)
        {
            var buffer = new char[2048];
            int read;
            while ((read = await reader.ReadAsync(buffer.AsMemory(), pumping.Token)) > 0)
                lock (output)
                    output.Append(buffer, read);
        }
        var pumps = Task.WhenAll(Pump(process.StandardOutput), Pump(process.StandardError));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
            try
            {
                await pumps.WaitAsync(PipeDrainGrace, timeout.Token);
            }
            catch (TimeoutException)
            {
                // The output that arrived is kept; only the exit status decides the result.
                await pumping.CancelAsync();
                try { await pumps; } catch (OperationCanceledException) { }
            }
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            _ = pumps.ContinueWith(finished => finished.Exception, TaskScheduler.Default);
            cancellationToken.ThrowIfCancellationRequested();
            throw new WorkspaceException("The command exceeded its time limit and was stopped.");
        }
        string text;
        lock (output) text = output.ToString();
        return $"exit {process.ExitCode}\n{text}";
    }

    /// <summary>
    /// The output of a command within a character limit: the beginning and the end are kept and what lies between them is
    /// replaced by a marker that says how much was left out, because the end of a build or a test run holds its errors.
    /// </summary>
    internal sealed class BoundedOutput(int limit)
    {
        private readonly int _headLimit = Math.Max(1, limit) / 2;
        private readonly int _tailLimit = Math.Max(1, limit) - Math.Max(1, limit) / 2;
        private readonly StringBuilder _head = new();
        private readonly StringBuilder _tail = new();
        private long _total;

        public void Append(char[] buffer, int count)
        {
            _total += count;
            var offset = 0;
            if (_head.Length < _headLimit)
            {
                offset = Math.Min(count, _headLimit - _head.Length);
                _head.Append(buffer, 0, offset);
            }

            if (offset < count)
            {
                _tail.Append(buffer, offset, count - offset);
                if (_tail.Length > _tailLimit * 2)
                    _tail.Remove(0, _tail.Length - _tailLimit);
            }
        }

        public override string ToString()
        {
            if (_tail.Length > _tailLimit)
                _tail.Remove(0, _tail.Length - _tailLimit);
            var omitted = _total - _head.Length - _tail.Length;
            return omitted <= 0
                ? _head.ToString() + _tail
                : $"{_head}\n... [{omitted} characters omitted from the middle of the output; {_total} in total, the first {_head.Length} and the last {_tail.Length} are shown] ...\n{_tail}";
        }
    }
}
