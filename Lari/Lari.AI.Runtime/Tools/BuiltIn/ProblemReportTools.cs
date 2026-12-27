using System.Collections.Concurrent;
using System.ComponentModel;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Memory.Application;
using Lari.AI.Runtime.Providers.Recording;

namespace Lari.AI.Runtime.Tools.BuiltIn;

/// <summary>
/// <c>report_problem</c>: the way an agent that runs without a person watching (an evaluation, a batch, a background job) says that
/// something is broken. The reports are grouped in <see cref="IProblemReportStore"/>. Only an agent with
/// <c>AllowProblemReports</c> is offered it, and only in a run that cannot ask the user anything.
/// </summary>
public sealed partial class ProblemReportTools(IProblemReportStore store, IRunStore runs)
{
    /// <summary>Name of the tool.</summary>
    public const string ToolName = "report_problem";

    private const int MaxDescriptionCharacters = 500;
    private const int MaxReportsPerRun = 3;
    // Above this the counts start again, so a long-lived host cannot grow without bound.
    private const int MaxCountedRuns = 10_000;
    private static readonly string[] Categories = ["tool", "data", "instruction", "permission", "other"];
    private readonly ConcurrentDictionary<Guid, int> _reports = new();

    private const string Answer = "Recorded. Nobody reads or answers this while the run is in progress: "
        + "continue without the broken part if you can, and say in your final answer what could not be done.";

    /// <summary>The <c>report_problem</c> tool.</summary>
    [LariTool(
        ToolName, Annotation = "Reporting a problem",
        Risk = ToolRisk.ReadOnly,
        RequiredPermissions = [LariPermissions.ToolsExecute])]
    [Description("Records that something is broken and stops you from doing the task properly (a tool that keeps failing, missing access, "
        + "contradictory instructions, missing data) when nobody is watching the run. Describe the problem in one or two sentences. "
        + "Never include secrets, credentials, personal data or the content of files. Nobody answers during the run.")]
    public async Task<string> ReportProblem(
        ToolInvocationContext context,
        [Description("What is broken, in one or two sentences, without secrets or file content.")] string description,
        [Description("What kind of problem it is: tool, data, instruction, permission or other.")] string category = "other",
        [Description("The name of the tool that is broken, when the problem is a tool.")] string? toolName = null,
        CancellationToken cancellationToken = default)
    {
        var text = string.Join(' ', (description ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (text.Length == 0)
        {
            return "Nothing was recorded: describe what is broken.";
        }

        // Secrets with a recognizable shape are masked; what still looks like one is refused.
        text = ChatRecordingRedactor.ScrubText(text, new ChatRecordingOptions());
        if (new SecretPatternMemoryWriteGuard().FindViolation(context.TenantId, context.UserId, text) is not null)
        {
            return "Nothing was recorded: the description looks like it contains a secret. Describe the problem without it.";
        }

        if (text.Length > MaxDescriptionCharacters)
        {
            text = text[..(char.IsHighSurrogate(text[MaxDescriptionCharacters - 1]) ? MaxDescriptionCharacters - 1 : MaxDescriptionCharacters)];
        }

        if (_reports.Count >= MaxCountedRuns)
        {
            _reports.Clear();
        }

        if (_reports.AddOrUpdate(context.RunId.Value, 1, (_, count) => count + 1) > MaxReportsPerRun)
        {
            return $"Nothing more was recorded: a run records at most {MaxReportsPerRun} problems. Continue without the broken part.";
        }

        var kind = Categories.FirstOrDefault(known => string.Equals(known, category?.Trim(), StringComparison.OrdinalIgnoreCase)) ?? "other";
        // A tool name is an identifier; anything else is not kept.
        var tool = toolName is { Length: > 0 and <= 128 } && toolName.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.')
            ? toolName
            : null;
        var run = await runs.GetAsync(context.RunId, context.TenantId, cancellationToken).ConfigureAwait(false);
        var now = DateTimeOffset.UtcNow;
        await store.RecordAsync(
            new ProblemReport(context.TenantId, run?.AgentId ?? new AgentId(Guid.Empty), kind, tool, text, GroupOf(text), 1, now, now, context.RunId),
            cancellationToken).ConfigureAwait(false);

        return Answer;
    }

    /// <summary>The group key duplicates share: case, numbers, ids and punctuation do not make a new problem.</summary>
    internal static string GroupOf(string description)
    {
        var normalized = NotLetters().Replace(description.ToLowerInvariant(), " ").Trim();
        return "problem:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)))[..16];
    }

    // Words holding a digit (ids, counts, times) go whole; then everything that is not a letter.
    [GeneratedRegex(@"(\w*\d\w*|[^\p{L}])+")]
    private static partial Regex NotLetters();
}
