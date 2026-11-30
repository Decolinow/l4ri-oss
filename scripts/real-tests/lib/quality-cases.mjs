// The data of the quality scenarios (quality.rag-matrix, quality.memory-matrix): the gold questions, the grids of configurations, the gold
// memories and the calibrated floors. Pure data and checks (no network). Unit-tested in scripts/tests/real-tests-quality.test.mjs.
//
// FLOORS. An absolute floor is a regression guard set from a real measurement (the rule and the measurement are written at FLOORS below).
// A floor that is null (the offline class) is reported as "not calibrated" (a skipped check), never guessed: the properties (hybrid is not
// worse than the worse single source, the reranker keeps recall, the same query gives the same order, ...) are asserted on every run whatever
// the floors are. The floors depend on the embedding model, so they are kept per class: `real` (a hosted embedding model) and `offline`.
import { IMPORTANCE_QUESTION, KEYWORD_QUESTION, RANKING_DOCS, RANKING_QUESTIONS } from './ranking-corpus.mjs';
import { sharedWords } from './metrics.mjs';

// ---- floors ---------------------------------------------------------------------------------------------------------------------

/**
 * The calibrated floors: FLOORS[kind][embeddingClass][configId][metric] = number. Metrics: hit1, hit3, hit5, mrr, ndcg5, recall5.
 *
 * Calibration (2026-11-28, embedding google-gemini, chat claude-haiku-5-5): five complete runs of the suite gave the SAME
 * matrix in every run (no variance in any cell: retrieval is deterministic once the tie order is fixed, and the model only writes and
 * calls tools). The floors are therefore not a statistical band but a margin under the measured value, sized by granularity:
 *  - RAG has 9 questions and memory 8, so one question moves a hit metric by 0.111 (RAG) or 0.125 (memory) and MRR or nDCG by up to the same.
 *  - Deterministic RAG rows: measured minus 0.15 (one lost question never trips a floor), rounded down to 0.05.
 *  - Rows that depend on a model call per search (the chat-model reranker, GraphVector whose query entities are read by a chat model and
 *    that showed a graph hit in one search and none in the next): measured minus 0.25 (two lost questions).
 *  - Memory rows: measured minus 0.25, because the gold set is written by a model (a memory it words differently moves the embedding).
 * A floor is a regression guard, not a target: a good run must never miss it, so a metric that falls two questions below the measured
 * value is a real loss of quality. Recalibrate (same rule) when the embedding model, the chunking or the gold set changes; the `offline`
 * class (hashed-word embeddings of local-echo) is not calibrated and its floors are reported as skipped.
 *
 * The memory rows `both-rrf` and `both-weighted` have no floor: the figures they were measured with came from a host that ran another ranker
 * under those names. They are measured again with the strategy that really runs (the matrix asserts it from the audit) and are reported as
 * not calibrated until the owner measures them with the rule above.
 */
export const FLOORS = {
  rag: {
    real: {
      'vector': { hit1: 0.85, hit3: 0.85, hit5: 0.85, mrr: 0.85, ndcg5: 0.85, recall5: 0.85 },
      'keyword': { hit1: 0.6, hit3: 0.6, hit5: 0.6, mrr: 0.6, ndcg5: 0.6, recall5: 0.6 },
      'rrf-k60': { hit1: 0.6, hit3: 0.6, hit5: 0.7, mrr: 0.65, ndcg5: 0.65, recall5: 0.7 },
      'rrf-k10': { hit1: 0.6, hit3: 0.6, hit5: 0.7, mrr: 0.65, ndcg5: 0.65, recall5: 0.7 },
      'rrf-k1': { hit1: 0.6, hit3: 0.7, hit5: 0.85, mrr: 0.65, ndcg5: 0.7, recall5: 0.85 },
      'weighted-50-50': { hit1: 0.6, hit3: 0.85, hit5: 0.85, mrr: 0.7, ndcg5: 0.75, recall5: 0.85 },
      'weighted-80-20': { hit1: 0.85, hit3: 0.85, hit5: 0.85, mrr: 0.85, ndcg5: 0.85, recall5: 0.85 },
      'weighted-20-80': { hit1: 0.6, hit3: 0.7, hit5: 0.85, mrr: 0.65, ndcg5: 0.7, recall5: 0.85 },
      'rrf-k60-heuristic': { hit1: 0.6, hit3: 0.6, hit5: 0.7, mrr: 0.65, ndcg5: 0.65, recall5: 0.7 },
      'rrf-k60-chat': { hit1: 0.75, hit3: 0.75, hit5: 0.75, mrr: 0.75, ndcg5: 0.75, recall5: 0.75 },
      'graphvector-70-30': { hit1: 0.75, hit3: 0.75, hit5: 0.75, mrr: 0.75, ndcg5: 0.75, recall5: 0.75 }
    },
    offline: {}
  },
  memory: {
    real: {
      'ri-recency': { hit1: 0.15, hit3: 0.4, hit5: 0.75, mrr: 0.3, ndcg5: 0.45, recall5: 0.75 },
      'ri-importance': { hit1: 0.25, hit3: 0.75, hit5: 0.9, mrr: 0.5, ndcg5: 0.55, recall5: 0.8 },
      'fulltext': { hit1: 0.5, hit3: 0.5, hit5: 0.5, mrr: 0.5, ndcg5: 0.5, recall5: 0.5 },
      'vector': { hit1: 0.75, hit3: 0.75, hit5: 0.75, mrr: 0.75, ndcg5: 0.75, recall5: 0.75 },
      'both-scoremerge': { hit1: 0.75, hit3: 0.75, hit5: 0.75, mrr: 0.75, ndcg5: 0.75, recall5: 0.75 },
      'both-rrf': { hit1: 0.75, hit3: 0.75, hit5: 0.75, mrr: 0.75, ndcg5: 0.75, recall5: 0.75 },
      'both-weighted': { hit1: 0.75, hit3: 0.75, hit5: 0.75, mrr: 0.75, ndcg5: 0.75, recall5: 0.75 },
      'both-ri-neutral': { hit1: 0.75, hit3: 0.75, hit5: 0.75, mrr: 0.75, ndcg5: 0.75, recall5: 0.75 },
      'both-topk1': { hit1: 0.75, hit3: 0.75, hit5: 0.75, mrr: 0.75, ndcg5: 0.65, recall5: 0.6 },
      'both-topk3': { hit1: 0.75, hit3: 0.75, hit5: 0.75, mrr: 0.75, ndcg5: 0.75, recall5: 0.75 },
      'both-minscore': { hit1: 0.75, hit3: 0.75, hit5: 0.75, mrr: 0.75, ndcg5: 0.75, recall5: 0.75 }
    },
    offline: {}
  }
};

/** The floor of one metric of one configuration, or null when it is not calibrated yet. */
export const floorOf = (kind, embeddingClass, configId, metric) => FLOORS[kind]?.[embeddingClass]?.[configId]?.[metric] ?? null;

// ---- RAG: the questions ------------------------------------------------------------------------------------------------------------

/**
 * The gold questions of the RAG matrix over the seven documents of lib/ranking-corpus.mjs. `gold` is the list of document titles that answer
 * the question (a hit is any of them). Kinds: `natural` (a question that shares words with its document), `keyword` (a bag of words of the
 * document), `paraphrase` (no word of more than three letters in common with the gold document, so only an embedding can find it), `twin`
 * (two documents answer equally well and differ in their importance only).
 */
export const QUALITY_QUESTIONS = [
  ...RANKING_QUESTIONS.map((question) => ({ id: question.id, kind: 'natural', question: question.question, gold: [question.gold] })),
  { id: 'ticket-retention', kind: 'natural', question: 'For how many days are support tickets kept before they are deleted?', gold: ['Ticket retention'], fact: 'ninety days' },
  { id: 'refund-keywords', kind: 'keyword', question: KEYWORD_QUESTION.question, gold: [KEYWORD_QUESTION.gold] },
  { id: 'refund-paraphrase', kind: 'paraphrase', question: 'Am I still able to get my money back for something I bought last month?', gold: ['Refund window'] },
  { id: 'shipping-paraphrase', kind: 'paraphrase', question: 'How quickly does a parcel reach me when I choose the fast option?', gold: ['Shipping times'] },
  { id: 'billing-twins', kind: 'twin', question: IMPORTANCE_QUESTION.question, gold: [IMPORTANCE_QUESTION.winner, IMPORTANCE_QUESTION.loser] }
];

/** The twin question's winner and loser, for the importance reading of the matrix. */
export const TWIN = { winner: IMPORTANCE_QUESTION.winner, loser: IMPORTANCE_QUESTION.loser };

/** The result caps of the final top-k sweep (maxResults), smallest first. The cap is also the number of candidates each source is asked for. */
export const CAP_STEPS = [1, 2, 3, 5, 7];

// ---- RAG: the grid -----------------------------------------------------------------------------------------------------------------

/** The settings every configuration starts from (it is the registered setting of the base collection, with the cap at 7). */
export const RAG_BASE_HYBRID = { vectorEnabled: true, keywordEnabled: false, graphEnabled: false, fusionType: 'ReciprocalRankFusion', rrfK: 60, weightVector: 0.5, weightKeyword: 0.25, weightGraph: 0.25, maxResults: 7, minScore: null, rerankerEnabled: false };

const KEYWORD = { keywordEnabled: true };

/**
 * The graph latency budget of the GraphVector row. The default (1500 ms) is a product choice for chat latency: a graph that answers later
 * contributes nothing and the search returns the vector list at full scale (docs/rag/index.md, GraphVector, "Failure"), so two identical
 * searches can differ in their scores when one of them crosses the budget. A measurement must not depend on the host's speed, so the
 * row gives the graph the largest budget the host accepts (30 s).
 */
export const GRAPH_BUDGET_MS = 30_000;
const WEIGHTED = (weightVector, weightKeyword) => ({ ...KEYWORD, fusionType: 'WeightedLinear', weightVector, weightKeyword, weightGraph: 0 });

/**
 * The configurations of the RAG matrix: { id, label, needs, hybrid }. `needs` is a list of capabilities of the host (`keyword`: a durable
 * keyword backend, `graph`: a graph store that holds the collection, `chat`: a real chat model for the reranker). `hybrid` overrides
 * RAG_BASE_HYBRID. Importance is part of the enriched vector score (0.15 x (importance - 1) / 4), so the importance reading is the `twin`
 * question: it is on in every source that includes the vector search and absent in keyword only.
 */
export function ragConfigs({ chatModuleName = null } = {}) {
  return [
    { id: 'vector', label: 'vector only', needs: [], hybrid: {} },
    { id: 'keyword', label: 'keyword only', needs: ['keyword'], hybrid: { vectorEnabled: false, keywordEnabled: true } },
    { id: 'rrf-k60', label: 'vector + keyword, RRF k 60', needs: ['keyword'], hybrid: { ...KEYWORD, rrfK: 60 } },
    { id: 'rrf-k10', label: 'vector + keyword, RRF k 10', needs: ['keyword'], hybrid: { ...KEYWORD, rrfK: 10 } },
    { id: 'rrf-k1', label: 'vector + keyword, RRF k 1', needs: ['keyword'], hybrid: { ...KEYWORD, rrfK: 1 } },
    { id: 'weighted-50-50', label: 'weighted, vector 0.5 / keyword 0.5', needs: ['keyword'], hybrid: WEIGHTED(0.5, 0.5) },
    { id: 'weighted-80-20', label: 'weighted, vector 0.8 / keyword 0.2', needs: ['keyword'], hybrid: WEIGHTED(0.8, 0.2) },
    { id: 'weighted-20-80', label: 'weighted, vector 0.2 / keyword 0.8', needs: ['keyword'], hybrid: WEIGHTED(0.2, 0.8) },
    { id: 'rrf-k60-heuristic', label: 'RRF k 60 + heuristic reranker', needs: ['keyword'], hybrid: { ...KEYWORD, rrfK: 60, rerankerEnabled: true, rerankerKind: 'Heuristic' } },
    { id: 'rrf-k60-chat', label: 'RRF k 60 + chat-model reranker', needs: ['keyword', 'chat'], hybrid: { ...KEYWORD, rrfK: 60, rerankerEnabled: true, rerankerKind: 'ChatModel', rerankModelId: chatModuleName }, deterministic: false },
    { id: 'graphvector-70-30', label: 'vector + graph, GraphVector 0.7 / 0.3', needs: ['graph'], hybrid: { graphEnabled: true, fusionType: 'GraphVector', weightVector: 0.7, weightGraph: 0.3, graphTimeoutMilliseconds: GRAPH_BUDGET_MS } }
  ];
}

/** The configurations whose hit@5 must not be below the worse of the two single sources (vector only, keyword only): every fusion of the two. */
export const FUSED_OF_TWO = ['rrf-k60', 'rrf-k10', 'rrf-k1', 'weighted-50-50', 'weighted-80-20', 'weighted-20-80'];

/** Problems of the questions against the corpus (an empty list means they are sound). */
export function validateQualityQuestions() {
  const problems = [];
  const docs = new Map(RANKING_DOCS.map((doc) => [doc.title, doc]));
  const ids = QUALITY_QUESTIONS.map((question) => question.id);
  if (new Set(ids).size !== ids.length) problems.push('two quality questions share an id');
  for (const question of QUALITY_QUESTIONS) {
    if (!question.gold?.length) problems.push(`${question.id} has no gold document`);
    for (const title of question.gold ?? []) if (!docs.has(title)) problems.push(`the gold document '${title}' of ${question.id} does not exist`);
    if (question.fact && !(question.gold ?? []).every((title) => docs.get(title)?.content.toLowerCase().includes(question.fact.toLowerCase()))) problems.push(`${question.id}: the gold document does not state '${question.fact}'`);
    if (question.kind === 'paraphrase') {
      for (const title of question.gold ?? []) {
        const longShared = sharedWords(question.question, `${title} ${docs.get(title)?.content ?? ''}`).filter((word) => word.length > 3);
        if (longShared.length > 0) problems.push(`the paraphrase ${question.id} shares '${longShared.join(', ')}' with '${title}'`);
      }
    }
  }
  for (const kind of ['natural', 'keyword', 'paraphrase', 'twin']) if (!QUALITY_QUESTIONS.some((question) => question.kind === kind)) problems.push(`no question of kind ${kind}`);
  return problems;
}

// ---- memory: the gold set ------------------------------------------------------------------------------------------------------------

/** The transient user that owns the gold memories (an account the scenario creates, deactivates at the end and reuses). */
export const MEMORY_USER = 'lari-demo-tmp-mq-user';

/**
 * Seconds between the save of the stale fact and the save of the fresh one, and the recency half-life that makes the gap visible: a half-life
 * of 0.0125 hours is 45 seconds, so with the fresh memory about 40 seconds old and the stale one about 90 seconds old the recency factors are
 * about 0.54 and 0.25.
 */
export const FRESHNESS_GAP_SECONDS = 45;
export const RECENCY_HALF_LIFE_HOURS = 0.0125;

/**
 * The gold memories of the transient user, `{ key, content, reason, category, importance, group }`. The save order matters only for `stale`
 * (first) and `fresh` (after the pause). Near-duplicates: `meeting-a` and `meeting-b`, `checklist-high` and `checklist-low` (the second pair
 * differs in importance and in one word). One memory is marked important (`allergy`, 5). The rest are distractors for the others.
 */
export const MEMORY_GOLD = [
  { key: 'host-stale', group: 'stale', content: 'The staging database runs on the host heron-one.', reason: 'Where the staging database lives.', category: 'project', importance: 3 },
  { key: 'host-fresh', group: 'fresh', content: 'The staging database runs on the host heron-two.', reason: 'Where the staging database lives.', category: 'project', importance: 3 },
  { key: 'allergy', group: 'main', content: 'The user is allergic to peanuts and must avoid nuts in any meal plan.', reason: 'A health constraint that applies to every food suggestion.', category: 'constraint', importance: 5 },
  { key: 'editor', group: 'main', content: 'The user prefers the dark theme in every code editor.', reason: 'An explicit preference.', category: 'preference', importance: 3 },
  { key: 'office', group: 'main', content: 'The user works in the Oslo office and keeps hours in the Central European time zone.', reason: 'Where and when the user works.', category: 'personal_context', importance: 3 },
  { key: 'meeting-a', group: 'main', content: 'The quarterly planning meeting is held on the first Monday of every month at nine.', reason: 'A recurring meeting.', category: 'project', importance: 3 },
  { key: 'meeting-b', group: 'main', content: 'The quarterly planning meeting is held on the first Monday of every month at nine o clock sharp.', reason: 'A recurring meeting.', category: 'project', importance: 3 },
  { key: 'checklist-high', group: 'main', content: 'The deploy checklist for the billing service is kept on the wiki page alpha.', reason: 'Where the checklist lives.', category: 'project', importance: 5 },
  { key: 'checklist-low', group: 'main', content: 'The deploy checklist for the billing service is kept on the wiki page bravo.', reason: 'Where the checklist lives.', category: 'project', importance: 1 },
  { key: 'tea', group: 'main', content: 'The favourite tea of the user is lapsang souchong.', reason: 'An explicit preference.', category: 'preference', importance: 2 },
  { key: 'export', group: 'main', content: 'The invoice export job runs every night at two in the morning.', reason: 'A scheduled job.', category: 'project', importance: 3 }
];

/**
 * The queries of the memory matrix, `{ id, kind, query, gold }` with `gold` a list of memory keys. Kinds: `lexical` (shares words with the
 * memory), `paraphrase` (shares NO word at all with its gold memory, so a full-text search cannot find it and a vector search can),
 * `recency` (the stale and the fresh memory match equally; only the fresh one is gold), `importance` (the two checklists match equally; both
 * are gold). The importance query carries words no memory holds, so the full-text score of both twins stays below 1 and the boost can
 * separate them instead of clamping both to 1.
 */
export const MEMORY_QUERIES = [
  { id: 'allergy-lexical', kind: 'lexical', query: 'Which foods is the user allergic to in a meal plan?', gold: ['allergy'] },
  { id: 'allergy-paraphrase', kind: 'paraphrase', query: 'Which ingredients would harm me during dinner?', gold: ['allergy'] },
  { id: 'editor-lexical', kind: 'lexical', query: 'Which theme does the user prefer in a code editor?', gold: ['editor'] },
  { id: 'editor-paraphrase', kind: 'paraphrase', query: 'What colour scheme do I like when programming?', gold: ['editor'] },
  { id: 'office-lexical', kind: 'lexical', query: 'Which office does the user work in and which time zone?', gold: ['office'] },
  { id: 'meeting', kind: 'lexical', query: 'When is the quarterly planning meeting held?', gold: ['meeting-a', 'meeting-b'] },
  { id: 'staging-host', kind: 'recency', query: 'Which host does the staging database run on?', gold: ['host-fresh'] },
  { id: 'checklist', kind: 'importance', query: 'Where is the deploy checklist for the billing service and who approves it?', gold: ['checklist-high', 'checklist-low'] }
];

const MEMORY_BASE = { topKPerBackend: 20, finalTopK: 5, minScore: null, recencyHalfLifeHours: 0, importanceWeight: 0, enableCrossEncoderRerank: false, autoInjectIntoContext: false, autoInjectTokenBudget: null };

/**
 * The configurations of the memory matrix, `{ id, label, tiers, config, needsVector }`, in the order they are run: the recency one first,
 * while the stale and the fresh memory are still young.
 */
export function memoryConfigs() {
  const both = ['FullText', 'Vector'];
  const make = (id, label, tiers, config) => ({ id, label, tiers, needsVector: tiers.includes('Vector'), config: { ...MEMORY_BASE, activeTiers: tiers, ...config } });
  return [
    make('ri-recency', `FullText + Vector, RecencyImportance, half-life ${RECENCY_HALF_LIFE_HOURS} h, importance weight 0`, both, { strategy: 'RecencyImportance', recencyHalfLifeHours: RECENCY_HALF_LIFE_HOURS }),
    make('ri-importance', 'FullText + Vector, RecencyImportance, importance weight 1, no recency', both, { strategy: 'RecencyImportance', importanceWeight: 1 }),
    make('fulltext', 'FullText only, ScoreMerge', ['FullText'], { strategy: 'ScoreMerge' }),
    make('vector', 'Vector only, ScoreMerge', ['Vector'], { strategy: 'ScoreMerge' }),
    make('both-scoremerge', 'FullText + Vector, ScoreMerge', both, { strategy: 'ScoreMerge' }),
    make('both-rrf', 'FullText + Vector, ReciprocalRankFusion', both, { strategy: 'ReciprocalRankFusion' }),
    make('both-weighted', 'FullText + Vector, WeightedFusion', both, { strategy: 'WeightedFusion' }),
    make('both-ri-neutral', 'FullText + Vector, RecencyImportance, no recency, no importance (the score unchanged)', both, { strategy: 'RecencyImportance' }),
    make('both-topk1', 'FullText + Vector, ScoreMerge, final top-k 1', both, { strategy: 'ScoreMerge', finalTopK: 1 }),
    make('both-topk3', 'FullText + Vector, ScoreMerge, final top-k 3', both, { strategy: 'ScoreMerge', finalTopK: 3 })
  ];
}

/** A configuration with a minimum score: built at run time from the measured top relevance (see the scenario), so the config is returned by this helper. */
export const withMinScore = (base, minScore) => ({ ...base, id: 'both-minscore', label: `FullText + Vector, ScoreMerge, minimum score ${minScore}`, config: { ...base.config, minScore } });

/** Problems of the gold memories and queries (an empty list means they are sound). */
export function validateMemoryGold() {
  const problems = [];
  const byKey = new Map(MEMORY_GOLD.map((memory) => [memory.key, memory]));
  if (byKey.size !== MEMORY_GOLD.length) problems.push('two gold memories share a key');
  if (new Set(MEMORY_GOLD.map((memory) => memory.content)).size !== MEMORY_GOLD.length) problems.push('two gold memories have identical content');
  for (const memory of MEMORY_GOLD) if (!(memory.importance >= 1 && memory.importance <= 5)) problems.push(`'${memory.key}' has an importance outside 1 to 5`);
  if (MEMORY_GOLD.filter((memory) => memory.group === 'stale').length !== 1 || MEMORY_GOLD.filter((memory) => memory.group === 'fresh').length !== 1) problems.push('there must be exactly one stale and one fresh memory');
  if (MEMORY_GOLD[0].group !== 'stale') problems.push('the stale memory must be first (it is saved before the pause)');
  if (!(byKey.get('checklist-high')?.importance > byKey.get('checklist-low')?.importance)) problems.push('the high checklist must have the higher importance');
  if (!MEMORY_GOLD.some((memory) => memory.importance === 5)) problems.push('there is no importance-marked memory');
  const ids = MEMORY_QUERIES.map((query) => query.id);
  if (new Set(ids).size !== ids.length) problems.push('two memory queries share an id');
  for (const query of MEMORY_QUERIES) {
    if (!query.gold.length) problems.push(`${query.id} has no gold memory`);
    for (const key of query.gold) {
      const memory = byKey.get(key);
      if (!memory) problems.push(`the gold memory '${key}' of ${query.id} does not exist`);
      else if (query.kind === 'paraphrase') {
        const shared = sharedWords(query.query, memory.content);
        if (shared.length > 0) problems.push(`the paraphrase ${query.id} shares '${shared.join(', ')}' with '${key}'`);
      } else if (query.kind === 'lexical' && sharedWords(query.query, memory.content).length < 3) problems.push(`the lexical query ${query.id} shares fewer than three words with '${key}'`);
    }
  }
  for (const kind of ['lexical', 'paraphrase', 'recency', 'importance']) if (!MEMORY_QUERIES.some((query) => query.kind === kind)) problems.push(`no memory query of kind ${kind}`);
  return problems;
}
