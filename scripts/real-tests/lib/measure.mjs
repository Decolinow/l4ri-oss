// The arms, the spend ceiling and the tables of the measurement of the optional RAG and memory settings (rag-measure.mjs).
// Pure: no network. Unit-tested in scripts/tests/real-tests-measure.test.mjs.
import { createHash } from 'node:crypto';

/** The most one paid measurement may spend. --max-usd can only lower it. */
export const MAX_USD = 2;

/** Assumed price of the models in US$ per million tokens, for the reservations made before each call. Override with --price-in / --price-out. */
export const PRICES = { inputPerM: 1, outputPerM: 5 };

const RRF = { vectorEnabled: true, keywordEnabled: true, graphEnabled: false, fusionType: 'ReciprocalRankFusion', maxResults: 10 };
const VECTOR = { ...RRF, keywordEnabled: false };
// The deadline keeps a slow model from stalling the run: past it the host keeps the fused order and reports reranker:failed.
const RERANKER = { rerankerEnabled: true, rerankerKind: 'ChatModel', rerankTimeoutMilliseconds: 15000 };
const RERANK = { ...RRF, ...RERANKER };
const HYDE = { ...RRF, hydeEnabled: true };

/**
 * RAG arms. `base` is the arm each one is compared with. `current` sends no configuration (what a collection gets today) and must stay
 * first: it runs before any configuration is stored. `rrf` is the same written out, without the graph.
 */
export const RAG_ARMS = [
  { id: 'current', hybridSearch: null },
  { id: 'rrf', base: 'current', hybridSearch: RRF },
  { id: 'vector-only', decision: 'D1', base: 'rrf', hybridSearch: VECTOR },
  { id: 'stopwords', base: 'rrf', hybridSearch: { ...RRF, keywordDropStopWords: true } },
  { id: 'lexical-content', base: 'rrf', hybridSearch: { ...RRF, lexicalIncludesContent: true } },
  { id: 'compact', base: 'rrf', hybridSearch: { ...RRF, compactPassages: true } },
  { id: 'rerank', decision: 'D3', base: 'rrf', hybridSearch: RERANK, call: 'rerank' },
  { id: 'rerank-limited', decision: 'D3', base: 'rerank', hybridSearch: { ...RERANK, rerankCandidateLimit: 10, rerankBoundedOutput: true }, call: 'rerank' },
  { id: 'rerank-neutral', decision: 'D3', base: 'rerank', hybridSearch: { ...RERANK, rerankLanguageNeutralPrompt: true }, call: 'rerank' },
  { id: 'hyde', base: 'rrf', hybridSearch: HYDE, call: 'hyde' },
  { id: 'hyde-as-documents', base: 'hyde', hybridSearch: { ...HYDE, hydeAnswersAsDocuments: true }, call: 'hyde' },
  { id: 'weighted-0.8-0.2', decision: 'D1', base: 'rrf', hybridSearch: { ...RRF, fusionType: 'WeightedLinear', weightVector: 0.8, weightKeyword: 0.2 } },
  { id: 'rrf-k20', decision: 'D1', base: 'rrf', hybridSearch: { ...RRF, rrfK: 20 } },
  { id: 'vector+rerank', decision: 'D3', base: 'vector-only', hybridSearch: { ...VECTOR, ...RERANKER }, call: 'rerank' },
  { id: 'vector+compact', base: 'vector-only', hybridSearch: { ...VECTOR, compactPassages: true } }
];

/** Memory arms: each changes the tenant ranking policy the host has today. `rerank` needs a chat client name. */
export const MEMORY_ARMS = [
  { id: 'current', policy: {} },
  { id: 'no-importance', base: 'current', policy: { importanceWeight: 0 } },
  { id: 'rrf', base: 'current', policy: { strategy: 'ReciprocalRankFusion', rrfK: 60 } },
  { id: 'rerank', decision: 'D3', base: 'current', policy: { enableCrossEncoderRerank: true }, needsModel: true }
];

/** The arms that call a chat model per question run on this many of the questions, so the whole plan stays under the ceiling. */
export const MODEL_QUESTIONS = 30;

/** `count` of the questions, evenly spaced (the set is ordered by class, so each class keeps its share). Deterministic. */
export function modelSubset(questions, count = MODEL_QUESTIONS) {
  if (questions.length <= count) return questions;
  return Array.from({ length: count }, (_, index) => questions[Math.floor((index * questions.length) / count)]);
}

/** Upper-bound tokens of one step. `corpusTokens` bounds what a reranker can be shown of the corpus. */
export function stepTokens(step, { corpusTokens = 0 } = {}) {
  switch (step) {
    case 'ingest': return { input: corpusTokens * 4 + 3000, output: 4000 };
    case 'search': return { input: 100, output: 0 };
    case 'rerank': return { input: corpusTokens + 700, output: 1000 };
    case 'hyde': return { input: 400, output: 1600 };
    case 'memory-save': return { input: 40000, output: 6000 };
    case 'memory-arm': return { input: 30000, output: 3000 };
    case 'memory-arm-rerank': return { input: 60000, output: 9000 };
    default: throw new Error(`Unknown step '${step}'.`);
  }
}

export const usdOf = ({ input, output }, prices = PRICES) => (input * prices.inputPerM + output * prices.outputPerM) / 1_000_000;

/** The reservation of one RAG arm, in US$. Arms without a model call also search the negative questions. */
export function armUsd(arm, { corpusTokens, questions, negatives = 0, prices = PRICES }) {
  const step = (name) => usdOf(stepTokens(name, { corpusTokens }), prices);
  return arm.call
    ? Math.min(questions, MODEL_QUESTIONS) * (step('search') + step(arm.call))
    : (questions + negatives) * step('search');
}

/** The reservation of every step of a measurement, in US$. Without `modelArms` the arms that call a model for their setting are left out. */
export function planUsd({ corpusTokens, questions, negatives = 0, prices = PRICES, memory = true, modelArms = true }) {
  const step = (name) => usdOf(stepTokens(name, { corpusTokens }), prices);
  const rag = step('ingest') + RAG_ARMS.filter((arm) => modelArms || !arm.call)
    .reduce((sum, arm) => sum + armUsd(arm, { corpusTokens, questions, negatives, prices }), 0);
  const mem = memory ? step('memory-save') + MEMORY_ARMS.filter((arm) => modelArms || !arm.needsModel)
    .reduce((sum, arm) => sum + step(arm.needsModel ? 'memory-arm-rerank' : 'memory-arm'), 0) : 0;
  return { rag, memory: mem, total: rag + mem };
}

/** A chat call of a reranker or of HyDE costs hundreds of tokens; the query embedding of a question costs a few. */
export const MODEL_CALL_TOKENS = 100;

/** Why an arm that calls a model cannot be started on this host, or null. */
export function skipReason(arm, { modelArms, rerankModelId, hydeAvailable, hydeStatus }) {
  if (!arm.call) return null;
  if (!modelArms) return 'model arms were not asked for (--model-arms or LARI_MEASURE_MODEL_ARMS=1)';
  if (arm.call === 'rerank' && !rerankModelId) return 'LARI_MEASURE_RERANK_MODEL is not set';
  if (arm.call === 'hyde' && hydeAvailable !== true) {
    return hydeAvailable === false
      ? 'the host has no HyDE (hydeAvailable is false; Rag:HyDE:Enabled is off)'
      : `the host does not say whether it has HyDE (search-settings/effective, HTTP ${hydeStatus})`;
  }
  return null;
}

/** The degradations of a search summary that belong to the model stage of the arm. */
export function degradedStages(arm, degradations) {
  const prefix = arm.call === 'hyde' ? 'hyde:' : 'reranker:';
  return (degradations ?? []).filter((entry) => String(entry).startsWith(prefix));
}

/** Why the figures of a model arm do not measure its setting, or null. */
export function failureReason(arm, { asked, tokens, explained, degradations }) {
  if (!arm.call) return null;
  if (!explained) return 'the host returns no search summary (explain=true), so a degraded stage cannot be seen';
  const degraded = degradedStages(arm, degradations);
  if (degraded.length) return `the stage degraded (${[...new Set(degraded)].join(', ')}) after ${asked} questions`;
  if (tokens !== undefined && (!(tokens > 0) || tokens < MODEL_CALL_TOKENS * asked)) return `no model tokens (${tokens} in ${asked} questions)`;
  return null;
}

export class SpendCeilingError extends Error {}

/**
 * The spend ceiling of a run. A step is reserved before it is made and refused when the larger of what was reserved and what the usage
 * ledger reports, plus the step, would pass the ceiling: the ledger is written in the background, so it alone could be late.
 */
export class SpendGuard {
  constructor(maxUsd = MAX_USD) {
    if (!(maxUsd > 0) || maxUsd > MAX_USD) throw new Error(`The ceiling must be above 0 and at most US$ ${MAX_USD}.`);
    this.maxUsd = maxUsd;
    this.reserved = 0;
    this.measured = 0;
  }

  get spent() {
    return Math.max(this.reserved, this.measured);
  }

  reserve(usd) {
    if (this.spent + usd > this.maxUsd) throw new SpendCeilingError(`Spend ceiling: US$ ${this.spent.toFixed(4)} of ${this.maxUsd} used, the next step needs up to ${usd.toFixed(4)}.`);
    this.reserved = this.spent + usd;
  }

  /** Takes the usage report of the window of this run; refuses a report that cannot bound the spend. */
  observe(report) {
    const unpriced = report?.supporting?.unpricedCalls ?? 0;
    if (unpriced > 0) throw new SpendCeilingError(`Spend ceiling: ${unpriced} calls have no price, so the spend is unknown. Register the model prices on the host.`);
    this.measured = report?.totalCost ?? 0;
    if (this.measured > this.maxUsd) throw new SpendCeilingError(`Spend ceiling: the host reports US$ ${this.measured.toFixed(4)}, above ${this.maxUsd}.`);
  }
}

/** Fingerprint of the evaluation set: two reports are comparable only when it is equal. Line endings do not count. */
export const fingerprint = (texts) => createHash('sha256').update(texts.join('\u0000').replace(/\r\n/g, '\n')).digest('hex').slice(0, 12);

export const COLUMNS = ['questions', 'hit1', 'hit5', 'mrr', 'recall5', 'factRecall5', 'p50Ms', 'p95Ms', 'tokens', 'costUsd', 'usdPerQuestion', 'emptyRate'];

/** The metrics named `rag:<arm>` / `memory:<arm>` of a report, as name to row. */
export function rowsOf(report) {
  return Object.fromEntries((report?.scenarios ?? []).flatMap((scenario) => Object.entries(scenario.metrics ?? {}).filter(([key]) => /^(rag|memory):/.test(key))));
}

const cell = (value) => (value === undefined || value === null ? '' : typeof value === 'number' ? Number(value.toFixed(6)) : value);
const table = (header, rows) => [`| ${header.join(' | ')} |`, `|${' --- |'.repeat(header.length)}`, ...rows.map((row) => `| ${row.map(cell).join(' | ')} |`), ''];

/** One table per area: every arm with its accuracy, latency and token cost, and the difference of hit@1 in questions against its base. */
export function measureMarkdown({ commit, date, url, set, label, rows }) {
  const lines = ['# Optional settings measured', '', `- Commit: ${commit}`, `- Date: ${date}`, `- Host: ${url}`, `- Evaluation set: ${set}`, ...(label ? [`- Label: ${label}`] : []), '', 'A difference of less than two questions decides nothing. emptyRate is the share of negative questions answered with no result.', ''];
  for (const [area, arms] of [['rag', RAG_ARMS], ['memory', MEMORY_ARMS]]) {
    const measured = arms.filter((arm) => rows[`${area}:${arm.id}`]);
    if (!measured.length) continue;
    lines.push(`## ${area}`, '', ...table(['arm', 'against', ...COLUMNS, 'hit@1 questions'], measured.map((arm) => {
      const row = rows[`${area}:${arm.id}`];
      if (row.didNotRun) return [arm.id, arm.base ?? '-', `did not run: ${row.didNotRun.replaceAll('|', '/')}`, ...COLUMNS.slice(1).map(() => ''), ''];
      const base = rows[`${area}:${arm.base}`]?.didNotRun ? undefined : rows[`${area}:${arm.base}`];
      // An arm on a subset carries its base's hit@1 on those same questions.
      return [arm.id, arm.base ?? '-', ...COLUMNS.map((column) => row[column]), base ? Math.round((row.hit1 - (row.baseHit1 ?? base.hit1)) * row.questions) : ''];
    })));
  }
  return lines.join('\n');
}

/** The same arm of two runs side by side, for a setting of the host (the keyword analyzer, D4) that needs a restart between them. */
export function compareMarkdown(first, second) {
  if (first.set !== second.set) throw new Error(`The two runs measured different evaluation sets (${first.set}, ${second.set}).`);
  const columns = COLUMNS.filter((column) => column !== 'questions');
  const names = Object.keys(first.rows).filter((name) => second.rows[name]);
  return [`# ${first.label || 'first'} against ${second.label || 'second'}`, '', 'Each cell is first / second.', '',
    ...table(['arm', ...columns], names.map((name) => [name, ...columns.map((column) => `${cell(first.rows[name][column])} / ${cell(second.rows[name][column])}`)]))].join('\n');
}
