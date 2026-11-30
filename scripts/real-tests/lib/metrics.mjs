// Information-retrieval metrics of the quality scenarios (quality.rag-matrix, quality.memory-matrix). Pure functions, no network.
// Unit-tested in scripts/tests/real-tests-quality.test.mjs.
//
// A ranking is a list of keys, best first (document titles for RAG, memory keys for memory). Relevance is binary: a key is relevant when it is
// in the gold set of the query. A key that occurs twice counts at its first position only (a document is relevant once, however many of its
// chunks the search returns), which `dedupeRanked` does first.

/** The first occurrence of every key, in order (empty and null keys are dropped). */
export function dedupeRanked(keys) {
  const seen = new Set();
  const out = [];
  for (const key of keys ?? []) {
    if (key === null || key === undefined || key === '' || seen.has(key)) continue;
    seen.add(key);
    out.push(key);
  }
  return out;
}

const goldSetOf = (gold) => new Set(Array.isArray(gold) ? gold : [gold]);

/** The 1-based rank of the first key that is in the gold set, or 0 when none is. */
export function firstGoldRank(ranked, gold) {
  const wanted = goldSetOf(gold);
  return ranked.findIndex((key) => wanted.has(key)) + 1;
}

/** The 1-based rank of one key, or 0. */
export const rankOf = (ranked, key) => ranked.indexOf(key) + 1;

/** hit@k: 1 when at least one gold key is among the first k, else 0. */
export const hitAtK = (ranked, gold, k) => {
  const rank = firstGoldRank(ranked, gold);
  return rank >= 1 && rank <= k ? 1 : 0;
};

/** Reciprocal rank: 1 / rank of the first gold key, 0 when there is none (no cut-off: the whole list counts). */
export const reciprocalRank = (ranked, gold) => {
  const rank = firstGoldRank(ranked, gold);
  return rank === 0 ? 0 : 1 / rank;
};

/** recall@k: the share of the gold keys that are among the first k (0 when the gold set is empty). */
export function recallAtK(ranked, gold, k) {
  const wanted = goldSetOf(gold);
  if (wanted.size === 0) return 0;
  return ranked.slice(0, k).filter((key) => wanted.has(key)).length / wanted.size;
}

/** precision@k: the share of the first k positions that hold a gold key (positions past the end of the list count as misses). */
export function precisionAtK(ranked, gold, k) {
  const wanted = goldSetOf(gold);
  return k > 0 ? ranked.slice(0, k).filter((key) => wanted.has(key)).length / k : 0;
}

/** nDCG@k with binary relevance: DCG = sum of rel_i / log2(i + 1), divided by the DCG of the ideal list (all gold keys first). */
export function ndcgAtK(ranked, gold, k) {
  const wanted = goldSetOf(gold);
  if (wanted.size === 0) return 0;
  const gain = (position) => 1 / Math.log2(position + 1);
  let dcg = 0;
  ranked.slice(0, k).forEach((key, index) => {
    if (wanted.has(key)) dcg += gain(index + 1);
  });
  let ideal = 0;
  for (let position = 1; position <= Math.min(k, wanted.size); position++) ideal += gain(position);
  return ideal === 0 ? 0 : dcg / ideal;
}

/** The metrics of one query: { hit1, hit3, hit5, rr, ndcg5, recall5 }. The list is de-duplicated first. */
export function evaluateQuery(rankedKeys, gold) {
  const ranked = dedupeRanked(rankedKeys);
  return {
    hit1: hitAtK(ranked, gold, 1),
    hit3: hitAtK(ranked, gold, 3),
    hit5: hitAtK(ranked, gold, 5),
    rr: reciprocalRank(ranked, gold),
    ndcg5: ndcgAtK(ranked, gold, 5),
    recall5: recallAtK(ranked, gold, 5)
  };
}

/** The names of the aggregated metrics, in table order, with the label of each column. */
export const METRIC_COLUMNS = [['hit1', 'hit@1'], ['hit3', 'hit@3'], ['hit5', 'hit@5'], ['mrr', 'MRR'], ['ndcg5', 'nDCG@5'], ['recall5', 'recall@5']];

/** The mean of the per-query metrics: { n, hit1, hit3, hit5, mrr, ndcg5, recall5 } (all 0 for an empty list). */
export function aggregate(perQuery) {
  const n = perQuery.length;
  const mean = (pick) => (n === 0 ? 0 : perQuery.reduce((sum, entry) => sum + pick(entry), 0) / n);
  return { n, hit1: mean((e) => e.hit1), hit3: mean((e) => e.hit3), hit5: mean((e) => e.hit5), mrr: mean((e) => e.rr), ndcg5: mean((e) => e.ndcg5), recall5: mean((e) => e.recall5) };
}

/** Rounds to `digits` decimals (a number, so JSON keeps it a number). */
export const round = (value, digits = 3) => Number(Number(value).toFixed(digits));

/** True when no value is smaller than the one before it (a tolerance absorbs floating point noise). */
export const isNonDecreasing = (numbers, epsilon = 1e-9) => numbers.every((value, index) => index === 0 || value >= numbers[index - 1] - epsilon);

/**
 * The floor to record for a measured value: the measurement minus a margin, rounded DOWN to a multiple of `step`, never below 0.
 * 0.917 with the default margin 0.1 and step 0.05 gives 0.8. A floor is a regression guard, not a target.
 */
export function suggestFloor(measured, margin = 0.1, step = 0.05) {
  const raw = Math.max(0, measured - margin);
  return round(Math.floor(raw / step + 1e-9) * step, 4);
}

/** A GitHub-flavoured Markdown table. A cell is escaped for the pipe. */
export function markdownTable(headers, rows) {
  const cell = (value) => String(value ?? '').replace(/\|/g, '/').replace(/\n/g, ' ');
  return [`| ${headers.map(cell).join(' | ')} |`, `| ${headers.map(() => '---').join(' | ')} |`, ...rows.map((row) => `| ${row.map(cell).join(' | ')} |`)].join('\n');
}

/** The lower-cased words of a text (letters and digits). */
export const wordsOf = (text) => (String(text ?? '').toLowerCase().match(/[\p{L}\p{N}]+/gu) ?? []);

/** The words two texts share (distinct, sorted). A paraphrase query of the quality scenarios must share none with its gold text. */
export function sharedWords(a, b) {
  const second = new Set(wordsOf(b));
  return [...new Set(wordsOf(a))].filter((word) => second.has(word)).sort();
}
