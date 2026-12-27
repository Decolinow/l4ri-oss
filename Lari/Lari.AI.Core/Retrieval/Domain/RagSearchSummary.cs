namespace Lari.AI.Core.Retrieval.Domain;

/// <summary>
/// What a collection search did besides returning results: the sources it asked for and the ones that answered, the stages that
/// failed or were skipped, and how many results the score floor removed. A caller uses it to tell "nothing was found" from "the search
/// could not run, or ran degraded".
/// </summary>
/// <param name="SourcesRequested">The sources the configuration enabled (<c>vector</c>, <c>keyword</c>, <c>graph</c>).</param>
/// <param name="SourcesAnswered">The requested sources that answered without a failure, also with no result.</param>
/// <param name="Degradations">One <c>stage:reason</c> entry per stage that failed or was skipped, for example <c>keyword:failed</c>, <c>reranker:failed</c> or <c>score-floor:skipped</c>.</param>
/// <param name="RemovedByScoreFloor">How many results the relevance floor dropped.</param>
/// <param name="ScoreFloorSkipped">Whether a floor was configured but not applied, because the scores were not on the scale it was set for.</param>
public sealed record RagSearchSummary(
    IReadOnlyList<string> SourcesRequested,
    IReadOnlyList<string> SourcesAnswered,
    IReadOnlyList<string> Degradations,
    int RemovedByScoreFloor = 0,
    bool ScoreFloorSkipped = false)
{
    /// <summary>A summary with nothing to report, for a search that did not collect one.</summary>
    public static RagSearchSummary Empty { get; } = new([], [], []);

    /// <summary>Whether any stage failed or was skipped.</summary>
    public bool IsDegraded => Degradations.Count > 0;

    /// <summary>Whether sources were requested and none of them answered: the search did not run, so an empty result list means nothing.</summary>
    public bool IsUnavailable => SourcesRequested.Count > 0 && SourcesAnswered.Count == 0;
}

/// <summary>The results of a collection search with the <see cref="RagSearchSummary"/> of how they were found.</summary>
/// <param name="Results">The results, best first.</param>
/// <param name="Summary">What the search did.</param>
public sealed record RagSearchOutcome(IReadOnlyList<RagQueryResult> Results, RagSearchSummary Summary);
