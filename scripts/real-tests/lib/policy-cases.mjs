// Pure helpers of the policy scenarios (no network): the catalogues of values the host must refuse for a memory search template, a
// RAG policy and the ranking policy, and the small functions that read ordering properties off a list of search results (the
// scenarios assert properties of an order, never exact scores). Unit-tested in scripts/tests/real-tests-policies.test.mjs.

// ---- values the host must refuse ---------------------------------------------------------------------------------------
// Each case is { label, body, pattern }: the body is sent as it is and the answer must be 400 with a message that matches the pattern
// (docs/api/index.md: "Memory search templates", "Search policy templates", "memory/ranking-policy").

/** Memory search templates (POST/PUT /api/admin/memory/policies). `name` is given by the caller. */
export const invalidMemoryTemplates = (name) => [
  { label: 'an unknown tier', body: { name, config: { activeTiers: ['Telepathy'] } }, pattern: /unknown memory tier/i },
  { label: 'a top-k per backend of 0', body: { name, config: { topKPerBackend: 0 } }, pattern: /TopKPerBackend/i },
  { label: 'a top-k per backend of 51', body: { name, config: { topKPerBackend: 51 } }, pattern: /TopKPerBackend/i },
  { label: 'a final top-k of 21', body: { name, config: { finalTopK: 21 } }, pattern: /FinalTopK/i },
  { label: 'a final top-k of 0', body: { name, config: { finalTopK: 0 } }, pattern: /FinalTopK/i },
  { label: 'a negative final top-k', body: { name, config: { finalTopK: -3 } }, pattern: /FinalTopK/i },
  { label: 'a minimum score below 0', body: { name, config: { minScore: -0.1 } }, pattern: /MinScore/i },
  { label: 'a minimum score above 1', body: { name, config: { minScore: 1.01 } }, pattern: /MinScore/i },
  { label: 'a negative recency half-life', body: { name, config: { recencyHalfLifeHours: -1 } }, pattern: /RecencyHalfLifeHours/i },
  { label: 'an importance weight above 1', body: { name, config: { importanceWeight: 1.5 } }, pattern: /ImportanceWeight/i },
  { label: 'a negative importance weight', body: { name, config: { importanceWeight: -0.5 } }, pattern: /ImportanceWeight/i },
  { label: 'an auto-injection token budget of 0', body: { name, config: { autoInjectTokenBudget: 0 } }, pattern: /AutoInjectTokenBudget/i },
  { label: 'a name of 121 characters', body: { name: 'n'.repeat(121) }, pattern: /at most 120/i },
  { label: 'a blank name', body: { name: '   ' }, pattern: /policy name/i }
];

/** The tenant ranking policy (PUT /api/admin/memory/ranking-policy): `base` is a valid body, each case breaks one field. */
export const invalidRankingPolicies = (base) => [
  { label: 'a top-k per backend of 0', body: { ...base, topKPerBackend: 0 }, pattern: /TopKPerBackend/i },
  { label: 'a top-k per backend of 51', body: { ...base, topKPerBackend: 51 }, pattern: /TopKPerBackend/i },
  { label: 'a final top-k of 0', body: { ...base, finalTopK: 0 }, pattern: /FinalTopK/i },
  { label: 'a final top-k of 21', body: { ...base, finalTopK: 21 }, pattern: /FinalTopK/i },
  { label: 'a minimum score of 1.5', body: { ...base, minScore: 1.5 }, pattern: /MinScore/i },
  { label: 'a negative recency half-life', body: { ...base, recencyHalfLifeHours: -2 }, pattern: /RecencyHalfLifeHours/i },
  { label: 'an importance weight of 2', body: { ...base, importanceWeight: 2 }, pattern: /ImportanceWeight/i },
  { label: 'an auto-injection token budget of 0', body: { ...base, autoInjectTokenBudget: 0 }, pattern: /AutoInjectTokenBudget/i },
  { label: 'an auto-injection token budget of 4001', body: { ...base, autoInjectTokenBudget: 4001 }, pattern: /AutoInjectTokenBudget/i },
  { label: 'an RRF k of 0', body: { ...base, rrfK: 0 }, pattern: /RrfK/i },
  { label: 'a rerank candidate window of 51', body: { ...base, rerankCandidates: 51 }, pattern: /RerankCandidates/i },
  { label: 'a tier weight for an unknown tier', body: { ...base, tierWeights: { telepathy: 0.5 } }, pattern: /unknown tier/i },
  { label: 'a tier weight above 1', body: { ...base, tierWeights: { vector: 1.5 } }, pattern: /TierWeights/i }
];

/** The hybrid search settings of a valid RAG policy; a case replaces or adds fields. */
export const VALID_HYBRID = { vectorEnabled: true, keywordEnabled: false, graphEnabled: false, fusionType: 'ReciprocalRankFusion', rrfK: 60, maxResults: 5, rerankerEnabled: false };

/** RAG policies (POST/PUT /api/admin/rag/policies). `name` is given by the caller. */
export const invalidRagPolicies = (name) => [
  { label: 'a maximum of 0 results', body: { name, hybridSearch: { ...VALID_HYBRID, maxResults: 0 } }, pattern: /MaxResults/i },
  { label: 'a maximum of 21 results', body: { name, hybridSearch: { ...VALID_HYBRID, maxResults: 21 } }, pattern: /MaxResults/i },
  { label: 'an RrfK of 0', body: { name, hybridSearch: { ...VALID_HYBRID, rrfK: 0 } }, pattern: /RrfK/i },
  { label: 'a negative RrfK', body: { name, hybridSearch: { ...VALID_HYBRID, rrfK: -60 } }, pattern: /RrfK/i },
  { label: 'a negative vector weight', body: { name, hybridSearch: { ...VALID_HYBRID, weightVector: -0.1 } }, pattern: /weights must not be negative/i },
  { label: 'a negative keyword weight', body: { name, hybridSearch: { ...VALID_HYBRID, weightKeyword: -1 } }, pattern: /weights must not be negative/i },
  { label: 'a negative graph weight', body: { name, hybridSearch: { ...VALID_HYBRID, weightGraph: -0.25 } }, pattern: /weights must not be negative/i },
  { label: 'every source disabled', body: { name, hybridSearch: { ...VALID_HYBRID, vectorEnabled: false, keywordEnabled: false, graphEnabled: false } }, pattern: /at least one search source/i },
  { label: 'GraphVector fusion with no vector and no graph weight', body: { name, hybridSearch: { ...VALID_HYBRID, graphEnabled: true, fusionType: 'GraphVector', weightVector: 0, weightGraph: 0 } }, pattern: /GraphVector/i },
  { label: 'a chunk overlap equal to the chunk size', body: { name, chunking: { strategy: 'MarkdownAware', maxTokensPerChunk: 100, overlapTokens: 100, semanticBreakpointPercentile: 0.85 } }, pattern: /overlap/i },
  { label: 'a semantic percentile above 1', body: { name, chunking: { strategy: 'SemanticSimilarity', maxTokensPerChunk: 500, overlapTokens: 0, semanticBreakpointPercentile: 1.5 } }, pattern: /percentile/i },
  { label: 'chunking together with clearChunking', body: { name, chunking: { strategy: 'MarkdownAware', maxTokensPerChunk: 500, overlapTokens: 0, semanticBreakpointPercentile: 0.85 }, clearChunking: true }, pattern: /not both|ClearChunking/i },
  { label: 'a name of 121 characters', body: { name: 'n'.repeat(121) }, pattern: /at most 120/i },
  { label: 'a blank name', body: { name: ' ' }, pattern: /policy name/i }
];

// ---- ordering properties of a search result list -----------------------------------------------------------------------------

/** The chunk identity of a result, the way the host keys a chunk everywhere: `<documentId>-<chunkIndex>`. */
export const chunkKey = (result) => `${result.metadata?.documentId ?? 'unknown'}-${result.metadata?.chunkIndex ?? 0}`;

/** The chunk keys of a list of results, in order. */
export const orderOf = (results) => results.map(chunkKey);

/** The scores of a list of results, in order. */
export const scoresOf = (results) => results.map((result) => Number(result.score));

/** True when the numbers never increase (equal neighbours are fine). */
export const isNonIncreasing = (numbers) => numbers.every((value, index) => index === 0 || value <= numbers[index - 1] + 1e-12);

/** True when `prefix` is the start of `list`. */
export const isPrefixOf = (prefix, list) => prefix.length <= list.length && prefix.every((value, index) => value === list[index]);

/** True when no value occurs twice. */
export const allDistinct = (values) => new Set(values).size === values.length;

/** The 1-based rank of the first result whose title is `title`, or 0 when it is not in the list. */
export const rankOfTitle = (results, title) => results.findIndex((result) => result.metadata?.title === title) + 1;

/**
 * A relevance floor that keeps exactly the first `keep` results of a score list sorted best first: the middle between the last kept
 * score and the first dropped one. Null when there is nothing to separate (fewer than keep + 1 scores, or a tie at the cut).
 */
export function floorKeeping(scores, keep) {
  if (!Number.isInteger(keep) || keep < 1 || scores.length <= keep) return null;
  const kept = scores[keep - 1];
  const dropped = scores[keep];
  if (!(kept > dropped)) return null;
  return Number(((kept + dropped) / 2).toPrecision(12));
}

/** A floor above every score of a list (the search must then return nothing). */
export const floorAbove = (scores) => Number((Math.max(0, ...scores) + 0.5).toFixed(6));

// ---- memory audit entries ----------------------------------------------------------------------------------------------------

/** The strategy the memory service resolved for a search entry (`resolvedStrategy`), or null. */
export const strategyOf = (entry) => entry?.resolvedStrategy ?? entry?.ResolvedStrategy ?? null;

/** True for a search entry whose query excerpt was redacted (after an erasure of the user or a retention sweep). */
export const isRedacted = (entry) => entry?.detail === '[redacted]' && Boolean(entry?.deletedAt ?? entry?.DeletedAt);

// ---- fusion arithmetic of the search modes (retrieval-policy.keyword-modes, .reranker, .graph-modes) ---------------------------------
// The hybrid fusion is arithmetic over the candidate lists of the sources, so a test that has read the lists can predict every score
// exactly instead of asserting a loose property. docs/rag/index.md ("Hybrid search and fusion", "Relevance floor").

/** True when two numbers are equal up to `epsilon` (relative to the larger one, with an absolute floor of `epsilon`). */
export const closeTo = (a, b, epsilon = 1e-9) => Math.abs(a - b) <= epsilon * Math.max(1, Math.abs(a), Math.abs(b));

/** True when both lists have the same length and every pair is close. */
export const scoresClose = (actual, expected, epsilon = 1e-9) => actual.length === expected.length && actual.every((value, index) => closeTo(value, expected[index], epsilon));

/** The scores of a single-source reciprocal rank fusion of `count` results: `1 / (k + rank)` for rank 1 to count. */
export const rrfRankScores = (count, k = 60) => Array.from({ length: count }, (_, index) => 1 / (k + index + 1));

/** The reciprocal rank fusion of ranked key lists (best first): a Map from key to the sum of `1 / (k + rank)` over the lists that hold it. */
export function expectedRrf(lists, k = 60) {
  const scores = new Map();
  for (const list of lists) {
    const seen = new Set();
    list.forEach((key, index) => {
      if (seen.has(key)) return;
      seen.add(key);
      scores.set(key, (scores.get(key) ?? 0) + 1 / (k + index + 1));
    });
  }
  return scores;
}

/**
 * The list a reciprocal rank fusion of two source lists gives at a cap: each source is cut to its first `cap` keys (the cap is also the number
 * of candidates a source is asked for), the lists are fused, equal scores keep the order of first appearance (the first list first, as the
 * host's fusion does) and the result is cut to `cap`. Returns [{ key, score }].
 */
export function expectedFusedList(firstKeys, secondKeys, cap, k = 60) {
  const fused = expectedRrf([firstKeys.slice(0, cap), secondKeys.slice(0, cap)], k);
  return [...fused].map(([key, score], position) => ({ key, score, position })).sort((a, b) => b.score - a.score || a.position - b.position).slice(0, cap).map(({ key, score }) => ({ key, score }));
}

/** Min-max normalization of a score list to [0, 1] (a list with no spread is all 1, as the fusion does). */
export function minMaxNormalized(scores) {
  const min = Math.min(...scores);
  const max = Math.max(...scores);
  return scores.map((score) => (max > min ? (score - min) / (max - min) : 1));
}

/** The fused score of every key of one source under weighted linear fusion: its normalized score times the weight. Map key -> score. */
export function expectedWeighted(keys, scores, weight) {
  const normalized = minMaxNormalized(scores);
  return new Map(keys.map((key, index) => [key, normalized[index] * weight]));
}

/** True when both lists hold the same members, whatever the order. */
export const sameMembers = (a, b) => a.length === b.length && new Set(a).size === new Set(b).size && a.every((value) => b.includes(value));

/** True when every member of `list` is a member of at least one of `supersets`. */
export const withinUnion = (list, ...supersets) => list.every((value) => supersets.some((superset) => superset.includes(value)));

/** The keys of the results whose score equals `score` (the tied head of a list). */
export const keysAtScore = (results, score, epsilon = 1e-9) => results.filter((result) => closeTo(Number(result.score), score, epsilon)).map(chunkKey);

// The heuristic reranker multiplies a fused score by `1 + 0.5 * (share of the distinct query words found in the passage)`.
export const HEURISTIC_MAX_BOOST = 0.5;

/** The distinct lower-cased words of a text, the way the host tokenizes (letters, digits and combining marks, composed form). */
export const lexicalTerms = (text) => new Set((String(text ?? '').normalize('NFC').match(/[\p{L}\p{N}\p{M}]+/gu) ?? []).map((word) => word.toLowerCase()));

/** The multiplier the heuristic reranker applies to a passage for a query: 1 to 1.5. */
export function heuristicBoost(query, content) {
  const queryTerms = lexicalTerms(query);
  if (queryTerms.size === 0) return 1;
  const contentTerms = lexicalTerms(content);
  const matched = [...queryTerms].filter((term) => contentTerms.has(term)).length;
  return 1 + Math.min(matched / queryTerms.size, 1) * HEURISTIC_MAX_BOOST;
}

/** The scores of a chat-model reranker over `count` candidates: `1 - i / count` for position i from 0. */
export const chatRerankScores = (count) => Array.from({ length: count }, (_, index) => 1 - index / count);

/** The keys of a result list ordered by a score map (best first, ties keep their list order). */
export const orderByScore = (keys, scoreOf) => keys.map((key, index) => ({ key, index, score: scoreOf(key) })).sort((a, b) => b.score - a.score || a.index - b.index).map((entry) => entry.key);

/** True when no two neighbouring scores of a (best first) list are equal: an order check is then unambiguous. */
export const allDistinctScores = (scores) => scores.every((score, index) => index === 0 || !closeTo(score, scores[index - 1]));

// ---- memory search results (memory-policies.search-effects) ------------------------------------------------------------------------

/** The parsed JSON of a `search_memory` tool result, or null when it is not JSON. */
export function parseToolJson(text) {
  try {
    return JSON.parse(text);
  } catch {
    return null;
  }
}

/** The memories of a `search_memory` result (empty for `found: false`), each { id, content, relevance }. */
// The tool serializes with the default options: `Content` and `Importance` keep their C# casing, the anonymous members are camelCase.
export const memoriesOf = (parsed) => (Array.isArray(parsed?.memories) ? parsed.memories.map((memory) => ({ id: memory.memoryId, content: String(memory.content ?? memory.Content ?? ''), relevance: Number(memory.relevance), importance: memory.importance ?? memory.Importance })) : []);


/** The number of results a memory search entry of the audit returned (its `returnedCount`; an older entry has the memory-id keyed score map, one key per returned memory). */
export const returnedCount = (entry) => {
  const count = entry?.returnedCount ?? entry?.ReturnedCount;
  return typeof count === 'number' ? count : Object.keys(entry?.perBackendScores ?? entry?.PerBackendScores ?? {}).length;
};
