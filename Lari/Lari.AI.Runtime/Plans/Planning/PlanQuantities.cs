using System.Globalization;
using System.Text.RegularExpressions;
using Lari.AI.Core.Plans.Domain;

namespace Lari.AI.Runtime.Plans.Planning;

/// <summary>
/// Keeps the counts a plan was asked for ("10 frutas") in its done criteria: a model may neither write another number for the
/// same thing nor drop a count when it changes a criterion.
/// </summary>
internal static partial class PlanQuantities
{
    /// <summary>One problem for each counted thing of <paramref name="request"/> that the criteria only state with another number.</summary>
    public static IEnumerable<PlanProblem> Replaced(string request, IEnumerable<string> criteria)
    {
        var asked = Read(request);
        var written = criteria.SelectMany(Read).ToHashSet();
        foreach (var thing in asked.GroupBy(quantity => quantity.Thing))
        {
            var numbers = thing.Select(quantity => quantity.Number).ToHashSet();
            if (written.Any(quantity => quantity.Thing == thing.Key)
                && !written.Any(quantity => quantity.Thing == thing.Key && numbers.Contains(quantity.Number)))
            {
                yield return new("changed_criterion",
                    $"The request asks for {string.Join(" or ", numbers)} of \"{thing.Key}\"; the done criteria must keep that number.");
            }
        }
    }

    /// <summary>One problem for each task whose new criteria lost a count the current ones have.</summary>
    public static IEnumerable<PlanProblem> Loosened(WorkPlan plan, IReadOnlyList<PlanOperation> operations)
    {
        foreach (var operation in operations)
        {
            var next = operation.Kind switch
            {
                PlanOperationKind.EditTask => operation.DoneWhen,
                PlanOperationKind.SplitTask => operation.Subtasks?.SelectMany(task => task.DoneWhen).ToList(),
                _ => null
            };
            if (next is null || operation.TaskId is null || plan.FindTask(operation.TaskId) is not { } task) continue;

            var kept = next.SelectMany(Texts).SelectMany(Read).ToHashSet();
            var lost = task.DoneWhen.SelectMany(Texts).SelectMany(Read).Any(quantity => !kept.Contains(quantity));
            // A split divides an artifact count between its parts.
            var fewer = task.DoneWhen.Where(check => check.Kind == DoneCheckKind.Artifact)
                .Any(check => next.Where(other => other.Kind == DoneCheckKind.Artifact && other.ArtifactKind == check.ArtifactKind)
                    .Sum(other => other.MinCount) < check.MinCount);
            if (lost || fewer)
            {
                yield return new("changed_criterion", "The done criteria may not ask for less or for another number than before.", task.Id);
            }
        }
    }

    public static IEnumerable<string> Texts(DoneCheck check)
        => [check.Description, .. check.Criteria.Select(criterion => criterion.Description)];

    private static IEnumerable<(long Number, string Thing)> Read(string? text)
        => Counted().Matches(text ?? string.Empty).Select(match => (
            long.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture),
            match.Groups[2].Value.ToLowerInvariant().TrimEnd('s')));

    [GeneratedRegex(@"(?<![\d.,])(\d{1,9})\s+(\p{L}{3,})", RegexOptions.CultureInvariant)]
    private static partial Regex Counted();
}
