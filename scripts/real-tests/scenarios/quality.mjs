// Quality of retrieval and memory search across configurations: measured metrics (hit@1, hit@3, hit@5, MRR, nDCG@5, recall@5) over gold
// questions, a table of the whole matrix in the report, properties the documentation promises, and absolute floors.
//
// quality.rag-matrix works on the small base collection `lari-demo-ranking` (seven documents, lib/ranking-corpus.mjs) and nine gold questions
// (lib/quality-cases.mjs: natural, keyword, paraphrase and a twin pair). For every configuration of the grid (vector only, keyword only, RRF with
// k 60/10/1, weighted fusion with three weight pairs, the heuristic and the chat-model reranker, GraphVector) it sets the hybrid settings of the
// collection, runs the questions, and evaluates the ranked DOCUMENTS (a document counts once, at its best chunk). Capabilities the host lacks
// (a durable keyword backend, a graph store, a real chat model) skip the configurations that need them; the rest of the matrix still runs.
// Only queries are embedded (a few tokens each); the chat-model reranker makes one small model call per question, on this small corpus only.
//
// quality.memory-matrix writes a gold set of eleven memories for a transient user (`lari-demo-tmp-mq-user`): paraphrase and lexical targets, two
// near-duplicate pairs, a stale and a fresh version of one fact, and an importance-marked memory. Memory has no direct write or search route,
// so a real model saves them with save_memory and searches with search_memory (exact arguments in the prompt, one run for many tool calls).
// Every search template configuration of the grid (tiers, ranking strategies, recency, importance, final top-k, minimum score) is applied to one
// template bound to one agent. Every memory, the template, the agent and the sessions are removed at the end; the account is deactivated.
// Then the five ranking strategies are set one by one on the TENANT ranking policy and run for two languages (the English gold set above and a
// pt-BR one for a second transient user, lib/memory-search-cases.mjs): the policy is read back, the audit entries of the searches must say the
// host ran the strategy of the row (GraphBoosted is skipped with a reason when the host graph recall is off), and precision@k, recall@k and MRR
// per strategy and language go to memory-retrieval-quality.md and .json in the report folder (lib/memory-quality-report.mjs).
//
// CALIBRATION. The properties are asserted on every run. The absolute floors (lib/quality-cases.mjs, FLOORS) are calibrated for the `real`
// embedding class from five complete runs on a real stack (google-gemini embeddings, claude-haiku-5-5): every run gave the same matrix, and each
// floor is the measured value minus a margin sized by granularity (0.15 for deterministic RAG rows, 0.25 for model-dependent rows and memory
// rows), rounded down to 0.05; the rule is written at FLOORS. The `offline` class has no floors (reported as a skipped check). Measured
// matrix: see the report tables; the numbers are also in the `matrix` metric of every run.
import { ApiClient } from '../lib/client.mjs';
import { ensureAccount, loginAs, passwordOf } from '../lib/accounts.mjs';
import { useFixture } from '../lib/fixtures.mjs';
import { METRIC_COLUMNS, aggregate, dedupeRanked, evaluateQuery, isNonDecreasing, rankOf, round, suggestFloor } from '../lib/metrics.mjs';
import { allDistinct, expectedFusedList, isNonIncreasing, isPrefixOf, orderOf, parseToolJson, minMaxNormalized, scoresClose, scoresOf, strategyOf } from '../lib/policy-cases.mjs';
import { CAP_STEPS, FRESHNESS_GAP_SECONDS, FUSED_OF_TWO, MEMORY_GOLD, MEMORY_QUERIES, MEMORY_USER, QUALITY_QUESTIONS, RAG_BASE_HYBRID, TWIN, floorOf, memoryConfigs, ragConfigs, withMinScore } from '../lib/quality-cases.mjs';
import { CORPORA, MATRIX_USER_PT } from '../lib/memory-search-cases.mjs';
import { openLane, writeLane } from '../lib/memory-lab.mjs';
import { runStrategyRows } from '../lib/memory-strategies.mjs';
import { RANKING_DOCS, RANKING_HYBRID } from '../lib/ranking-corpus.mjs';
import { listDocuments, searchCollection } from '../lib/rag.mjs';
import { REQUIRES_REAL } from '../lib/report.mjs';
import { startRun, toolCalls, usageOf, waitForRun } from '../lib/runs.mjs';
import { clip, sleep } from '../lib/util.mjs';

export const suite = 'quality';

const messageOf = (response) => response.json?.message ?? response.text ?? '';
const EPS = 1e-9;
const fixed = (value) => (Number.isFinite(value) ? value.toFixed(3) : String(value));

// ---- RAG matrix ----------------------------------------------------------------------------------------------------------------------

/** The base ranking collection (raw record) once its seven documents are indexed. */
async function rankingBase(t, ctx) {
  const collection = await useFixture(t, ctx, 'collection:ranking');
  const documents = await useFixture(t, ctx, 'documents:ranking');
  if ((documents.ready ?? 0) < 7) t.skip(`the ranking corpus is not indexed (${documents.ready ?? 0}/7 documents ready): run --seed`);
  t.addEvidence('collectionId', collection.id);
  return collection.raw;
}

/** Replaces the hybrid settings of the base ranking collection (the other fields stay as registered). */
const putHybrid = (ctx, raw, hybridSearch) => ctx.client.put(`/api/admin/rag/collections/${raw.id}`, {
  name: raw.name, description: raw.description, embeddingDimensions: raw.embeddingDimensions, isEnabled: true, hybridSearch,
  queryLogEnabled: raw.queryLogEnabled, embeddingModuleName: raw.embeddingModuleName, embeddingModel: raw.embeddingModel
});

/** A function that gives the title of a result (a result only the graph found has a document id and no title). */
async function titleResolver(ctx, raw) {
  const byId = new Map((await listDocuments(ctx, raw.id)).map((doc) => [String(doc.id), doc.title]));
  return (result) => result.metadata?.title ?? byId.get(String(result.metadata?.documentId)) ?? null;
}

/** Runs every question against the collection as configured now. Returns { lists } or { error }. */
async function searchAll(ctx, raw, questions, limit = 7) {
  const lists = [];
  for (const question of questions) {
    const found = await searchCollection(ctx, raw.id, question.question, limit);
    if (found.error) return { error: found.error };
    lists.push(found.results);
  }
  return { lists };
}

/** The per-question metrics, the aggregate and the readings of the matrix row for one configuration. */
function evaluateLists(titleOf, questions, lists) {
  const perQuery = questions.map((question, index) => {
    const ranked = dedupeRanked(lists[index].map(titleOf));
    return { id: question.id, kind: question.kind, ranked, ...evaluateQuery(ranked, question.gold) };
  });
  const paraphrase = aggregate(perQuery.filter((entry) => entry.kind === 'paraphrase'));
  const twin = perQuery.find((entry) => entry.kind === 'twin');
  const winner = rankOf(twin?.ranked ?? [], TWIN.winner);
  const loser = rankOf(twin?.ranked ?? [], TWIN.loser);
  return { perQuery, agg: aggregate(perQuery), paraphraseHit3: paraphrase.hit3, twinPrimaryFirst: winner >= 1 && loser >= 1 ? winner < loser : null };
}

const metricCells = (agg) => METRIC_COLUMNS.map(([key]) => fixed(agg[key]));

/** Records one floor check per calibrated floor of a configuration, and returns how many floors were not calibrated. */
function checkFloors(t, kind, embeddingClass, configId, label, agg) {
  let uncalibrated = 0;
  for (const [key, column] of METRIC_COLUMNS) {
    const floor = floorOf(kind, embeddingClass, configId, key);
    if (floor === null) uncalibrated++;
    else t.check(`floor: ${label} ${column} is at least ${floor} (measured ${fixed(agg[key])})`, agg[key] >= floor - EPS, { measured: agg[key], floor });
  }
  return uncalibrated;
}

/** The floors a measurement suggests, per configuration. */
const suggestedFloorsOf = (aggs) => Object.fromEntries(Object.entries(aggs).map(([id, agg]) => [id, Object.fromEntries(METRIC_COLUMNS.map(([key]) => [key, suggestFloor(agg[key])]))]));

async function ragMatrix(t, ctx) {
  const raw = await rankingBase(t, ctx);
  ctx.defer('restore the hybrid settings of the ranking collection', () => ctx.fixtures.restore('collection:ranking'), { always: true, scenario: true });
  const titleOf = await titleResolver(ctx, raw);
  const embeddingClass = /local-echo/i.test(raw.embeddingModuleName ?? '') ? 'offline' : 'real';
  const questions = QUALITY_QUESTIONS;
  const chatReason = ctx.chatUnavailableReason();
  const chatOk = !chatReason && !ctx.offline;
  const graphSummary = await ctx.client.get('/api/admin/graph/summary');
  const graphHolds = graphSummary.status === 200 && Number(graphSummary.json?.chunks ?? 0) > 0;
  const known = new Set(RANKING_DOCS.map((doc) => doc.title));
  t.addEvidence('embedding', `${raw.embeddingModuleName ?? '?'} (${embeddingClass})`);

  const matrix = new Map();
  const cache = {};
  const keywordRefusal = { text: null };

  for (const config of ragConfigs({ chatModuleName: ctx.provider?.name ?? null })) {
    if (config.needs.includes('chat') && !chatOk) {
      t.skipCheck(`${config.label}: matrix row`, chatReason ?? 'the offline provider cannot rank passages', REQUIRES_REAL);
      continue;
    }
    if (config.needs.includes('graph') && !graphHolds) {
      t.skipCheck(`${config.label}: matrix row`, 'the graph store holds no chunk of this collection (no graph store, or nothing indexed into it)');
      continue;
    }
    if (config.needs.includes('keyword') && keywordRefusal.text) {
      t.skipCheck(`${config.label}: matrix row`, keywordRefusal.text);
      continue;
    }
    const put = await putHybrid(ctx, raw, { ...RAG_BASE_HYBRID, ...config.hybrid });
    if (put.status !== 200) {
      const chatRefusal = config.needs.includes('chat');
      const reason = chatRefusal
        ? `the host refused the chat client '${config.hybrid.rerankModelId}' as a reranker (HTTP ${put.status}: ${clip(messageOf(put), 140)}); the keyword rows were measured before this one, so the keyword source is not at fault`
        : `the host refused this configuration (HTTP ${put.status}: ${clip(messageOf(put), 140)})${config.needs.includes('keyword') ? '; the keyword source needs a durable keyword backend (Neo4j)' : ''}`;
      if (config.id === 'vector') t.must('the collection accepts the vector-only configuration', false, reason);
      if (chatRefusal) {
        // The reranker name is validated against the chat clients the host lists. A host that does not list its provider cannot run this row;
        // that says nothing about the keyword backend, so it is a clean skip and the keyword refusal state stays untouched.
        t.skipCheck(`${config.label}: matrix row`, reason, REQUIRES_REAL);
      } else if (config.needs.includes('keyword')) {
        keywordRefusal.text = reason;
        if (!ctx.offline && !cache.keywordReported) {
          cache.keywordReported = true;
          t.check('the host accepts the keyword source (it is part of the product; a dry run on local-echo skips)', false, reason);
        } else t.skipCheck(`${config.label}: matrix row`, reason);
      } else t.skipCheck(`${config.label}: matrix row`, reason, config.needs.includes('chat') ? REQUIRES_REAL : undefined);
      continue;
    }
    const first = await searchAll(ctx, raw, questions);
    if (first.error) {
      t.check(`${config.label}: the searches answer`, false, first.error);
      continue;
    }
    const evaluated = evaluateLists(titleOf, questions, first.lists);
    matrix.set(config.id, { config, lists: first.lists, ...evaluated });

    const structural = first.lists.every((list) => isNonIncreasing(scoresOf(list)) && allDistinct(orderOf(list)) && list.length <= 7 && list.every((result) => known.has(titleOf(result))));
    t.check(`${config.label}: every list has non-increasing scores, no chunk twice, at most 7 results, and only documents of the collection`, structural, first.lists.map((list) => list.map(titleOf)));

    if (config.deterministic === false) {
      t.skipCheck(`${config.label}: the same query gives the same order twice`, 'a chat model chooses the order: it is not deterministic (the order it chose is reported in the matrix)');
    } else {
      const second = await searchAll(ctx, raw, questions);
      const same = !second.error && second.lists.every((list, index) => JSON.stringify(orderOf(list)) === JSON.stringify(orderOf(first.lists[index])) && scoresOf(list).every((score, position) => Math.abs(score - scoresOf(first.lists[index])[position]) < 1e-3));
      const drift = second.error ? [] : questions.map((question, index) => {
        const was = scoresOf(first.lists[index]);
        const now = scoresOf(second.lists[index]);
        const maxDelta = was.length === now.length ? Math.max(0, ...was.map((score, position) => Math.abs(score - now[position]))) : null;
        return { id: question.id, sameOrder: JSON.stringify(orderOf(second.lists[index])) === JSON.stringify(orderOf(first.lists[index])), maxScoreDelta: maxDelta === null ? 'different length' : round(maxDelta, 6), first: was.map((score) => round(score, 5)), second: now.map((score) => round(score, 5)) };
      }).filter((entry) => !entry.sameOrder || entry.maxScoreDelta === 'different length' || entry.maxScoreDelta >= 1e-3);
      if (config.needs.includes('graph') && !second.error && !same) {
        // The graph source reads the query with the host's entity extractor, a chat-model call per search, so the graph can find chunks in one
        // search and none in the next (docs/rag/index.md, GraphVector). A search without a graph hit returns the vector list at full scale, so
        // a difference is explained when one of the two passes is the vector-only list of that question (same order, scores min-max normalized to 0..1 as GraphVector does for one source).
        const vectorRow = matrix.get('vector');
        const asVector = (list, index) => vectorRow !== undefined && JSON.stringify(orderOf(list)) === JSON.stringify(orderOf(vectorRow.lists[index])) && scoresClose(scoresOf(list), minMaxNormalized(scoresOf(vectorRow.lists[index])), 1e-3);
        const unexplained = drift.filter((entry) => { const index = questions.findIndex((question) => question.id === entry.id); return !(asVector(first.lists[index], index) || asVector(second.lists[index], index)); });
        const withoutGraph = drift.filter((entry) => !unexplained.includes(entry)).map((entry) => entry.id);
        t.check(`${config.label}: determinism: every question asked twice gives the same list, or differs only by a search in which the graph found nothing (the vector list at full scale)`, unexplained.length === 0, unexplained);
        if (withoutGraph.length > 0) t.note(`${config.label}: the graph source answered differently between two identical searches for ${withoutGraph.join(', ')} (one search without a graph hit; the host reads the query with an entity-extraction model call). Order and scores otherwise repeat.`);
      } else t.check(`${config.label}: determinism: every question asked twice gives the same order and the same scores`, same, second.error ?? drift);
    }
  }
  t.must('the vector-only row was measured', matrix.has('vector'), 'no vector-only measurement');

  // ---- properties across rows ----
  const get = (id) => matrix.get(id);
  const vector = get('vector');
  const keyword = get('keyword');
  if (vector && keyword) {
    const worse = Math.min(vector.agg.hit5, keyword.agg.hit5);
    const worseRecall = Math.min(vector.agg.recall5, keyword.agg.recall5);
    for (const id of FUSED_OF_TWO.filter((entry) => get(entry))) {
      t.check(`${get(id).config.label}: hit@5 (${fixed(get(id).agg.hit5)}) is not below the worse single source (${fixed(worse)})`, get(id).agg.hit5 >= worse - EPS, { fused: get(id).agg.hit5, vector: vector.agg.hit5, keyword: keyword.agg.hit5 });
      t.check(`${get(id).config.label}: recall@5 (${fixed(get(id).agg.recall5)}) is not below the worse single source (${fixed(worseRecall)})`, get(id).agg.recall5 >= worseRecall - EPS, { fused: get(id).agg.recall5, vector: vector.agg.recall5, keyword: keyword.agg.recall5 });
    }
  } else t.skipCheck('hybrid and weighted fusion are not worse than the worse single source', 'the keyword-only row was not measured (it needs a durable keyword backend)');

  const off = get('rrf-k60');
  for (const id of ['rrf-k60-heuristic', 'rrf-k60-chat']) {
    if (off && get(id)) {
      t.check(`${get(id).config.label}: the reranker never lowers recall@5 (${fixed(get(id).agg.recall5)} against ${fixed(off.agg.recall5)} without it)`, get(id).agg.recall5 >= off.agg.recall5 - EPS, { reranked: get(id).agg.recall5, plain: off.agg.recall5 });
      t.check(`${get(id).config.label}: the reranker keeps the same documents in every list (it reorders, it does not reach further)`, get(id).perQuery.every((entry, index) => entry.ranked.length === off.perQuery[index].ranked.length && [...entry.ranked].sort().join('|') === [...off.perQuery[index].ranked].sort().join('|')), 'document sets differ');
    }
  }
  if (!get('rrf-k60-heuristic')) t.skipCheck('the heuristic reranker never lowers recall@5', 'it runs only in a fused search: the keyword row is missing');

  if (vector) t.check('importance: with the vector source the primary document (importance 5) ranks above its archive twin (importance 1)', vector.twinPrimaryFirst === true, { twin: vector.perQuery.find((entry) => entry.kind === 'twin')?.ranked });
  if (keyword) t.note(`Importance reading: vector only ranks the primary twin first = ${vector?.twinPrimaryFirst}; keyword only (no importance in the score) = ${keyword.twinPrimaryFirst}.`);

  // ---- final top-k (maxResults) ----
  // Semantics (docs/rag/index.md, "Final top-k under fusion"): maxResults is the depth of the final list AND the number of candidates every
  // source is asked for. For ONE source a smaller cap cuts the head of the same list, so the capped list is a prefix of the cap-7 list and
  // recall never drops as the cap grows. Under fusion a smaller cap fuses SHORTER source lists: a chunk that ranks 6th in the keyword list
  // gets no keyword score at cap 5, so the capped fused list is not the head of the cap-7 fused list and recall can go either way. What
  // holds exactly is the arithmetic: the capped fused list is the reciprocal rank fusion of the heads (top c) of the two single-source lists.
  const capLists = new Map();
  const sweep = async (row) => {
    const results = [];
    for (const cap of CAP_STEPS) {
      let lists = row.lists;
      if (cap !== 7) {
        const put = await putHybrid(ctx, raw, { ...RAG_BASE_HYBRID, ...row.config.hybrid, maxResults: cap });
        t.must(`the collection accepts maxResults ${cap}`, put.status === 200, `HTTP ${put.status} ${clip(messageOf(put), 160)}`);
        const found = await searchAll(ctx, raw, questions, 7);
        t.must(`the searches under maxResults ${cap} answer`, !found.error, found.error);
        lists = found.lists;
      }
      results.push({ cap, lists, ...evaluateLists(titleOf, questions, lists) });
    }
    capLists.set(row.config.id, results);
    return results;
  };
  for (const id of ['vector', 'keyword']) {
    const row = get(id);
    if (!row) {
      if (id !== 'vector') t.skipCheck('final top-k monotonicity of the keyword source', 'the keyword row is missing');
      continue;
    }
    const results = await sweep(row);
    const withinCap = results.every(({ cap, lists }) => lists.every((list) => list.length <= cap));
    const prefixes = results.every(({ lists }) => lists.every((list, index) => isPrefixOf(orderOf(list), orderOf(row.lists[index]))));
    const recalls = results.map((entry) => entry.agg.recall5);
    const hits = results.map((entry) => entry.agg.hit5);
    t.check(`final top-k, ${row.config.label}: a cap of ${CAP_STEPS.join(', ')} gives the head of the cap-7 list and never more than the cap`, withinCap && prefixes, { withinCap, prefixes });
    t.check(`final top-k, ${row.config.label}: recall@5 never decreases as the cap grows (${recalls.map(fixed).join(', ')}) and neither does hit@5 (${hits.map(fixed).join(', ')})`, isNonDecreasing(recalls) && isNonDecreasing(hits), { recalls, hits });
    t.metric(`capSweep.${id}`, { caps: CAP_STEPS, recall5: recalls.map((value) => round(value)), hit5: hits.map((value) => round(value)) });
  }
  const fusedRow = get('rrf-k60');
  const vectorSweep = capLists.get('vector');
  const keywordSweep = capLists.get('keyword');
  if (fusedRow && vectorSweep && keywordSweep) {
    const results = await sweep(fusedRow);
    const recalls = results.map((entry) => entry.agg.recall5);
    const hits = results.map((entry) => entry.agg.hit5);
    const wrong = [];
    for (const [step, { cap, lists }] of results.entries()) {
      lists.forEach((list, index) => {
        const keys = orderOf(list);
        const expected = expectedFusedList(orderOf(vectorSweep[step].lists[index]), orderOf(keywordSweep[step].lists[index]), cap, 60);
        const matches = JSON.stringify(keys) === JSON.stringify(expected.map((entry) => entry.key)) && scoresClose(scoresOf(list), expected.map((entry) => entry.score));
        if (list.length > cap || !matches) wrong.push({ cap, question: questions[index].id, got: keys, expected: expected.map((entry) => entry.key) });
      });
    }
    t.check(`final top-k, ${fusedRow.config.label}: a cap of ${CAP_STEPS.join(', ')} gives the reciprocal rank fusion of the top c of the vector list and the top c of the keyword list, never more than c`, wrong.length === 0, wrong.slice(0, 3));
    t.note(`Final top-k under fusion (${fusedRow.config.label}): recall@5 by cap ${CAP_STEPS.join(', ')} is ${recalls.map(fixed).join(', ')} and hit@5 is ${hits.map(fixed).join(', ')}. The fused list of a smaller cap is not the head of the larger one (the cap is also the depth of each source), so these values are reported, not asserted to rise.`);
    t.metric(`capSweep.${fusedRow.config.id}`, { caps: CAP_STEPS, recall5: recalls.map((value) => round(value)), hit5: hits.map((value) => round(value)) });
  } else if (!fusedRow) t.skipCheck('final top-k under fusion', 'the keyword row is missing');
  await putHybrid(ctx, raw, RANKING_HYBRID);

  // ---- floors, table, metrics ----
  let uncalibrated = 0;
  const aggs = {};
  for (const [id, row] of matrix) {
    aggs[id] = row.agg;
    uncalibrated += checkFloors(t, 'rag', embeddingClass, id, row.config.label, row.agg);
  }
  if (uncalibrated > 0) t.skipCheck('absolute floors', `${uncalibrated} floors are not calibrated yet (lib/quality-cases.mjs FLOORS): this embedding class has no calibration (only the real class does)`);
  const rows = [...matrix.values()].map((row) => [row.config.label, row.agg.n, ...metricCells(row.agg), fixed(row.paraphraseHit3), row.twinPrimaryFirst === null ? 'n/a' : row.twinPrimaryFirst ? 'yes' : 'no']);
  t.table(`RAG quality matrix (embedding ${raw.embeddingModuleName ?? '?'}${raw.embeddingModel ? ` / ${raw.embeddingModel}` : ''}, ${questions.length} gold questions, ${RANKING_DOCS.length} documents, documents de-duplicated, cap 7)`, ['Configuration', 'Queries', ...METRIC_COLUMNS.map(([, label]) => label), 'paraphrase hit@3', 'importance: primary above archive'], rows);
  t.table('Per question: rank of the best gold document (0 = not returned)', ['Question', 'Kind', ...[...matrix.values()].map((row) => row.config.id)], questions.map((question, index) => [question.id, question.kind, ...[...matrix.values()].map((row) => { const ranked = row.perQuery[index].ranked; return ranked.findIndex((title) => question.gold.includes(title)) + 1; })]));
  t.metric('matrix', Object.fromEntries([...matrix].map(([id, row]) => [id, { ...Object.fromEntries(METRIC_COLUMNS.map(([key]) => [key, round(row.agg[key])])), paraphraseHit3: round(row.paraphraseHit3), twinPrimaryFirst: row.twinPrimaryFirst }])));
  t.metric('suggestedFloors', { embeddingClass, margin: 0.1, floors: suggestedFloorsOf(aggs) });
}

// ---- memory matrix -------------------------------------------------------------------------------------------------------------------

const norm = (text) => String(text ?? '').trim().toLowerCase().replace(/\s+/g, ' ');
const CONTENT_KEY = new Map(MEMORY_GOLD.map((memory) => [norm(memory.content), memory.key]));

const argsOf = (call) => {
  if (call?.args && typeof call.args === 'object') return call.args;
  try {
    return JSON.parse(call?.args ?? '{}');
  } catch {
    return {};
  }
};

/** The memories of a search_memory result as { key, content, relevance, importance, createdAt }, best first. */
function readSearch(result) {
  const parsed = parseToolJson(result);
  if (!parsed) return null;
  const memories = Array.isArray(parsed.memories) ? parsed.memories : [];
  return {
    found: parsed.found !== false && memories.length > 0,
    config: parsed.config ?? null,
    items: memories.map((memory) => {
      const content = memory.content ?? memory.Content ?? '';
      return { key: CONTENT_KEY.get(norm(content)) ?? `unknown:${clip(content, 24)}`, content, relevance: Number(memory.relevance), importance: memory.importance ?? memory.Importance, createdAt: memory.createdAt ?? memory.CreatedAt };
    })
  };
}

/** One run as the transient user: returns { calls }. The sessions it creates are deleted by the user at the end of the scenario. */
async function runAs(t, ctx, user, agent, input) {
  const started = await startRun(user, { agent: { name: agent.name }, input });
  const done = await waitForRun(user, started.runId, { timeoutMs: 300_000 });
  t.addRun({ runId: started.runId }, usageOf(done.events));
  if (started.sessionId) ctx.defer(`delete session ${started.sessionId} of the memory user`, () => user.del(`/api/lari/sessions/${started.sessionId}`), { always: true, scenario: true });
  return { calls: toolCalls(done.events), state: done.state };
}

const savePrompt = (items) => `Call save_memory exactly once for each item below, in the order listed, with exactly these arguments (content, reason, category, importance). Do not change the text, do not merge or skip items. Then reply with the single word done.\n${items.map((item, index) => `${index + 1}. ${JSON.stringify({ content: item.content, reason: item.reason, category: item.category, importance: item.importance })}`).join('\n')}`;

/** Saves the items with the model (up to three attempts for what is still missing). `saved` maps key to { id, importance }. */
async function saveItems(t, ctx, user, agent, items, saved) {
  for (let attempt = 1; attempt <= 3; attempt++) {
    const missing = items.filter((item) => !saved.has(item.key));
    if (missing.length === 0) return;
    const run = await runAs(t, ctx, user, agent, savePrompt(missing));
    for (const call of run.calls.filter((entry) => entry.name === 'save_memory' && entry.isError === false)) {
      const parsed = parseToolJson(call.result);
      const id = parsed?.memoryId;
      if (!id) continue;
      ctx.defer(`delete memory ${id}`, () => user.del(`/api/lari/memories/${id}`), { always: true, scenario: true });
      const key = CONTENT_KEY.get(norm(argsOf(call).content));
      if (key && !saved.has(key)) saved.set(key, { id, importance: parsed.Importance ?? parsed.importance });
    }
  }
}

/** The search prompt: one search_memory call per entry, in order, with the exact text. */
const searchPrompt = (queries) => `Call search_memory once for each query below, in order, with the query text exactly as written and limit 5. Make every call, then reply with the single word done.\n${queries.map((query, index) => `${index + 1}. ${JSON.stringify(query)}`).join('\n')}`;

/** Runs the queries (a text that occurs twice is searched twice) and returns Map(text -> [reads]); up to two attempts for what is missing. */
async function searchMany(t, ctx, user, agent, texts) {
  const wanted = new Map();
  for (const text of texts) wanted.set(text, (wanted.get(text) ?? 0) + 1);
  const found = new Map();
  for (let attempt = 1; attempt <= 2; attempt++) {
    const todo = [];
    for (const [text, count] of wanted) for (let i = (found.get(text) ?? []).length; i < count; i++) todo.push(text);
    if (todo.length === 0) break;
    const run = await runAs(t, ctx, user, agent, searchPrompt(todo));
    for (const call of run.calls.filter((entry) => entry.name === 'search_memory' && entry.isError === false)) {
      const text = [...wanted.keys()].find((candidate) => norm(candidate) === norm(argsOf(call).query));
      const read = readSearch(call.result);
      if (!text || !read || (found.get(text) ?? []).length >= wanted.get(text)) continue;
      found.set(text, [...(found.get(text) ?? []), read]);
    }
  }
  return found;
}

/** The queries the base configuration asks twice: one without ties and the two twin queries. */
const REPEATED_QUERIES = MEMORY_QUERIES.filter((query) => ['allergy-lexical', 'staging-host', 'checklist'].includes(query.id));

/** The items of a read as [key, relevance] pairs, for the details of a failed check. */
const pairsOf = (read) => read.items.map((item) => [item.key, round(item.relevance, 5)]);

const needModel = (t, ctx) => {
  const reason = ctx.chatUnavailableReason();
  if (reason || ctx.offline) t.requiresRealProvider(reason ?? 'the offline provider cannot call save_memory and search_memory with arguments');
  return { provider: ctx.provider.name, model: ctx.model };
};

async function memoryMatrix(t, ctx) {
  const target = needModel(t, ctx);
  const embeddingClass = 'real';
  const account = await ensureAccount(t, ctx, MEMORY_USER, { profileIds: ['developer'] });
  const signed = await loginAs(ctx, MEMORY_USER);
  t.must('the transient memory user signs in', signed.status === 200 && Boolean(signed.json?.accessToken), `HTTP ${signed.status}`);
  const user = new ApiClient({ url: ctx.client.url, tenant: ctx.client.tenant, user: MEMORY_USER, password: passwordOf(ctx, MEMORY_USER) });
  const userId = signed.json.profile?.userId ?? account.userId;
  t.addEvidence('memoryUserId', userId);
  // A leftover of a stopped run: the account is transient, so its memories are erased first and again at the end.
  const erase = () => user.del('/api/lari/memories');
  const cleared = await erase();
  t.must('the memories of the transient user are cleared', cleared.status === 200, `HTTP ${cleared.status}`);
  ctx.defer('erase the memories of the transient memory user', erase, { always: true, scenario: true });

  const template = await ctx.client.post('/api/admin/memory/policies', { name: ctx.tmp('mq-template'), config: { activeTiers: ['FullText', 'Vector'], strategy: 'ScoreMerge', finalTopK: 5 } });
  t.must('the search template is created', template.status === 201, `HTTP ${template.status} ${clip(messageOf(template), 160)}`);
  ctx.defer('delete the memory quality template', () => ctx.client.del(`/api/admin/memory/policies/${template.json.id}`));
  const agent = await ctx.createAgent('mq', { provider: target.provider, model: target.model, body: { toolNames: ['save_memory', 'search_memory'], memoryPolicyId: template.json.id, systemPrompt: 'You are a precise test assistant. Use the memory tools exactly as the user asks, once per listed item, and answer with one word.' } });
  const setConfig = async (config) => {
    const response = await ctx.client.put(`/api/admin/memory/policies/${template.json.id}`, { name: template.json.name, config });
    t.must(`the template accepts the configuration ${config.strategy} ${config.activeTiers.join('+')}`, response.status === 200, `HTTP ${response.status} ${clip(messageOf(response), 160)}`);
  };

  // ---- write the gold set: the stale fact, a pause, then the fresh fact first and the rest ----
  const saved = new Map();
  await saveItems(t, ctx, user, agent, MEMORY_GOLD.filter((memory) => memory.group === 'stale'), saved);
  t.must('the stale memory was saved (a model decision, three attempts)', saved.has('host-stale'), 'save_memory was not called successfully');
  const staleAt = Date.now();
  await sleep(FRESHNESS_GAP_SECONDS * 1000);
  await saveItems(t, ctx, user, agent, [...MEMORY_GOLD.filter((memory) => memory.group === 'fresh'), ...MEMORY_GOLD.filter((memory) => memory.group === 'main')], saved);
  const missing = MEMORY_GOLD.filter((memory) => !saved.has(memory.key)).map((memory) => memory.key);
  t.must(`every gold memory was saved (a model decision; missing: ${missing.join(', ') || 'none'})`, missing.length === 0, missing);
  t.metric('savedAtOffsetSeconds', { fresh: Math.round((Date.now() - staleAt) / 1000) });

  // Settle: the saved memories are listed, and the tiers they reached tell whether the vector tier is active.
  let rows = [];
  await ctx.until(async () => {
    rows = (await user.get('/api/lari/memories')).json ?? [];
    return MEMORY_GOLD.every((memory) => rows.some((row) => row.id === saved.get(memory.key).id));
  }, { timeoutMs: 30_000, intervalMs: 1_000 });
  const mine = rows.filter((row) => [...saved.values()].some((entry) => entry.id === row.id));
  const tiersReached = [...new Set(mine.flatMap((row) => (row.tiers ?? []).map(String)))];
  const vectorActive = mine.length > 0 && mine.every((row) => (row.tiers ?? []).map(String).some((tier) => /vector|^1$/i.test(tier)));
  t.check('the saved memories are listed for the user', mine.length === MEMORY_GOLD.length, { listed: mine.length, expected: MEMORY_GOLD.length });
  t.note(`Tiers the memories reached: ${tiersReached.join(', ') || 'none reported'}; the vector tier is ${vectorActive ? 'active' : 'NOT active on every memory'}.`);
  const importances = MEMORY_GOLD.filter((memory) => ['allergy', 'checklist-high', 'checklist-low'].includes(memory.key)).map((memory) => [memory.key, memory.importance, Number(saved.get(memory.key)?.importance)]);
  t.check('the model stored the importance it was asked for (allergy 5, checklist 5 and 1)', importances.every(([, wanted, got]) => !Number.isFinite(got) || got === wanted), importances);

  // ---- run the grid ----
  const runs = new Map();
  const execute = async (config) => {
    if (config.needsVector && !vectorActive) {
      t.skipCheck(`${config.label}: matrix row`, 'the vector memory tier is not active on this host (the memories did not reach it)');
      return null;
    }
    await setConfig(config.config);
    const texts = MEMORY_QUERIES.map((query) => query.query);
    // The base configuration asks the lexical query and both twin queries (stale/fresh, high/low importance) twice: a twin pair is the
    // case where two memories can score alike, so the repeat shows whether equal scores keep one order.
    if (config.id === 'both-scoremerge') texts.push(...REPEATED_QUERIES.map((query) => query.query));
    const found = await searchMany(t, ctx, user, agent, texts);
    const answered = MEMORY_QUERIES.every((query) => (found.get(query.query) ?? []).length > 0);
    if (!t.check(`${config.label}: the model made every search_memory call (a model decision, retried once)`, answered, MEMORY_QUERIES.filter((query) => !(found.get(query.query) ?? []).length).map((query) => query.id))) return null;
    const perQuery = MEMORY_QUERIES.map((query) => {
      const read = found.get(query.query)[0];
      return { ...query, read, ranked: dedupeRanked(read.items.map((item) => item.key)), ...evaluateQuery(read.items.map((item) => item.key), query.gold) };
    });
    const entries = (await ctx.client.get(`/api/admin/memory-policy/audit?limit=500&userId=${encodeURIComponent(userId)}`)).json;
    const newest = (Array.isArray(entries) ? entries : []).filter((entry) => /search/i.test(String(entry.action)) || entry.action === 1).sort((a, b) => Date.parse(b.timestamp) - Date.parse(a.timestamp))[0];
    const row = { config, found, perQuery, agg: aggregate(perQuery), resolved: strategyOf(newest) };
    runs.set(config.id, row);

    const lists = perQuery.map((entry) => entry.read.items);
    t.check(`${config.label}: every list has non-increasing relevance, no memory twice and at most ${config.config.finalTopK} memories`, lists.every((items) => isNonIncreasing(items.map((item) => item.relevance)) && allDistinct(items.map((item) => item.content)) && items.length <= config.config.finalTopK), lists.map((items) => items.map((item) => [item.key, item.relevance])));
    const reported = perQuery.map((entry) => entry.read.config).find(Boolean);
    if (reported) t.check(`${config.label}: the tool reports the configuration the template resolved (${config.config.strategy}, ${config.tiers.join('+')}, final top-k ${config.config.finalTopK})`, reported.strategy === config.config.strategy && reported.finalTopK === config.config.finalTopK && JSON.stringify([...(reported.activeTiers ?? [])].sort()) === JSON.stringify([...config.tiers].sort()), reported);
    if (row.resolved) t.check(`${config.label}: the ranker that ran is the strategy the template names (${config.config.strategy}; a ranker that is not registered would degrade it, which the audit shows)`, row.resolved === config.config.strategy, { requested: config.config.strategy, ran: row.resolved });
    return row;
  };

  const configs = memoryConfigs();
  for (const config of configs) await execute(config);
  const base = runs.get('both-scoremerge');
  if (base) {
    // A minimum score from the measured top relevance: every query keeps its best memory, the tail below the floor goes.
    const tops = base.perQuery.map((entry) => entry.read.items[0]?.relevance).filter(Number.isFinite);
    const floor = tops.length ? Math.floor(Math.min(...tops) * 1e4) / 1e4 : 0;
    if (floor > 0 && floor <= 1) await execute(withMinScore(configs.find((config) => config.id === 'both-scoremerge'), floor));
    else t.skipCheck('a minimum score from the measured top relevance', 'no positive top relevance was measured');
  }

  // ---- properties ----
  const row = (id) => runs.get(id);
  const rankIn = (entry, key) => rankOf(entry.ranked, key);
  const kindOf = (kind) => (run) => aggregate(run.perQuery.filter((entry) => entry.kind === kind));

  const recency = row('ri-recency');
  if (recency) {
    const staging = recency.perQuery.find((entry) => entry.kind === 'recency');
    const fresh = rankIn(staging, 'host-fresh');
    const stale = rankIn(staging, 'host-stale');
    const itemOf = (key) => staging.read.items.find((item) => item.key === key);
    const ageOf = (key) => (itemOf(key)?.createdAt ? (Date.now() - Date.parse(itemOf(key).createdAt)) / 1000 : null);
    t.metric('recencyReading', { freshRank: fresh, staleRank: stale, freshAgeSeconds: ageOf('host-fresh'), staleAgeSeconds: ageOf('host-stale'), relevance: { fresh: itemOf('host-fresh')?.relevance, stale: itemOf('host-stale')?.relevance } });
    t.check('RecencyImportance with a half-life: the fresh version of the fact ranks above the stale one', fresh >= 1 && (stale === 0 || fresh < stale), { fresh, stale, items: staging.read.items.map((item) => [item.key, item.relevance, item.createdAt]) });
    if (itemOf('host-fresh') && itemOf('host-stale')) t.check('RecencyImportance with a half-life: the fresh memory scores more than the stale one (the boost separates two equal matches)', itemOf('host-fresh').relevance > itemOf('host-stale').relevance - EPS, { fresh: itemOf('host-fresh').relevance, stale: itemOf('host-stale').relevance });
  } else t.skipCheck('the fresh memory ranks above the stale one', 'the recency row was not measured');

  const importance = row('ri-importance');
  if (importance) {
    const twins = importance.perQuery.find((entry) => entry.kind === 'importance');
    const high = twins.read.items.find((item) => item.key === 'checklist-high');
    const low = twins.read.items.find((item) => item.key === 'checklist-low');
    t.metric('importanceReading', { highRank: rankIn(twins, 'checklist-high'), lowRank: rankIn(twins, 'checklist-low'), relevance: { high: high?.relevance, low: low?.relevance }, importance: { high: high?.importance, low: low?.importance } });
    if (high && low && Number(high.importance) > Number(low.importance)) t.check('RecencyImportance with importance weight 1: the memory with importance 5 ranks above its near-duplicate with importance 1', rankIn(twins, 'checklist-high') < rankIn(twins, 'checklist-low'), { high: [rankIn(twins, 'checklist-high'), high.relevance], low: [rankIn(twins, 'checklist-low'), low.relevance] });
    else t.skipCheck('importance raises rank', 'the twins did not come back with different importances (the model did not store the importance it was asked for, or one twin was not returned)');
  } else t.skipCheck('importance raises rank', 'the importance row was not measured');

  const fulltext = row('fulltext');
  const vector = row('vector');
  if (fulltext) {
    const lexical = kindOf('lexical')(fulltext);
    t.check(`FullText only finds every lexical query (hit@5 ${fixed(lexical.hit5)})`, lexical.hit5 === 1, fulltext.perQuery.filter((entry) => entry.kind === 'lexical').map((entry) => [entry.id, entry.ranked]));
    const paraphrase = kindOf('paraphrase')(fulltext);
    t.check(`a paraphrase that shares no word with its memory is NOT found by FullText only (hit@5 ${fixed(paraphrase.hit5)})`, paraphrase.hit5 === 0, fulltext.perQuery.filter((entry) => entry.kind === 'paraphrase').map((entry) => [entry.id, entry.ranked]));
    if (vector) {
      const semantic = kindOf('paraphrase')(vector);
      t.check(`the same paraphrases are found by the Vector tier (hit@5 ${fixed(semantic.hit5)} against ${fixed(paraphrase.hit5)} for FullText)`, semantic.hit5 > paraphrase.hit5, vector.perQuery.filter((entry) => entry.kind === 'paraphrase').map((entry) => [entry.id, entry.ranked, entry.read.items.map((item) => item.relevance)]));
    } else t.skipCheck('a paraphrase is found by Vector but not by FullText only', 'the vector row was not measured');
  }

  const both = row('both-scoremerge');
  if (both && fulltext && vector) {
    const worse = Math.min(fulltext.agg.hit5, vector.agg.hit5);
    t.check(`FullText + Vector (ScoreMerge) hit@5 ${fixed(both.agg.hit5)} is not below the worse single tier (${fixed(worse)})`, both.agg.hit5 >= worse - EPS, { both: both.agg.hit5, fulltext: fulltext.agg.hit5, vector: vector.agg.hit5 });
    t.check(`FullText + Vector (ScoreMerge) recall@5 ${fixed(both.agg.recall5)} is not below the worse single tier (${fixed(Math.min(fulltext.agg.recall5, vector.agg.recall5))})`, both.agg.recall5 >= Math.min(fulltext.agg.recall5, vector.agg.recall5) - EPS, { both: both.agg.recall5 });
  }
  if (both) {
    const meeting = both.perQuery.find((entry) => entry.id === 'meeting');
    t.check('near-duplicates: both versions of the meeting memory are returned (recall@5 = 1), neither hides the other', evaluateQuery(meeting.read.items.map((item) => item.key), meeting.gold).recall5 === 1, meeting.ranked);
    const repeatedReads = REPEATED_QUERIES.map((query) => ({ id: query.id, reads: both.found.get(query.query) ?? [] }));
    const drifted = repeatedReads.filter((entry) => entry.reads.length >= 2 && JSON.stringify(entry.reads[0].items.map((item) => item.key)) !== JSON.stringify(entry.reads[1].items.map((item) => item.key)));
    const repeatable = repeatedReads.filter((entry) => entry.reads.length >= 2);
    t.check('determinism: the same query twice gives the same memories in the same order (a lexical query and both twin queries, where two memories can score alike)', repeatable.length > 0 && drifted.length === 0, drifted.length ? drifted.map((entry) => ({ id: entry.id, first: pairsOf(entry.reads[0]), second: pairsOf(entry.reads[1]) })) : 'the model did not repeat any query');
    const topOne = row('both-topk1');
    const topThree = row('both-topk3');
    const headOf = (candidate, cap) => candidate.perQuery.every((entry, index) => entry.read.items.length <= cap && isPrefixOf(entry.read.items.map((item) => item.key), both.perQuery[index].read.items.map((item) => item.key)));
    // A failed head check shows the capped list next to the final top-k 5 list, with the relevance of each memory.
    const headDetail = (candidate) => candidate.perQuery.map((entry, index) => ({ id: entry.id, capped: pairsOf(entry.read), top5: pairsOf(both.perQuery[index].read) })).filter((entry) => !isPrefixOf(entry.capped.map(([key]) => key), entry.top5.map(([key]) => key)));
    if (topOne) t.check('final top-k 1: one memory per query, the head of the final top-k 5 list', headOf(topOne, 1), headDetail(topOne));
    if (topThree) t.check('final top-k 3: at most three memories per query, the head of the final top-k 5 list', headOf(topThree, 3), headDetail(topThree));
    const recalls = [topOne, topThree, both].filter(Boolean).map((candidate) => candidate.agg.recall5);
    t.check(`final top-k is monotonic: recall never decreases as the top-k grows (${recalls.map(fixed).join(', ')})`, isNonDecreasing(recalls), recalls);
    const floored = row('both-minscore');
    if (floored) {
      const floor = floored.config.config.minScore;
      t.check(`minimum score ${floor}: every returned relevance is at least the floor`, floored.perQuery.every((entry) => entry.read.items.every((item) => item.relevance >= floor - 1e-6)), floored.perQuery.map((entry) => entry.read.items.map((item) => item.relevance)));
      const floorDetail = floored.perQuery.map((entry, index) => ({ id: entry.id, floored: pairsOf(entry.read), top5: pairsOf(both.perQuery[index].read) })).filter((entry) => { const keys = entry.floored.map(([key]) => key); const baseKeys = entry.top5.map(([key]) => key); return !(isPrefixOf(keys, baseKeys) && (baseKeys.length === 0 || keys[0] === baseKeys[0])); });
      t.check(`minimum score ${floor}: every list is the head of the unfloored list and keeps the best memory`, floorDetail.length === 0, floorDetail);
    }
  }

  // ---- strategy rows on the tenant ranking policy: five strategies, two languages, the strategy that RAN is asserted, report written ----
  {
    const englishLane = await openLane(t, ctx, { id: 'matrix-en', userName: MEMORY_USER, corpus: CORPORA.en, clear: false, scope: 'scenario', existing: { user, userId } });
    // The English lane is the user that already holds the gold memories of the grid: adopt them instead of writing them again.
    for (const memory of MEMORY_GOLD) if (saved.has(memory.key)) englishLane.saved.set(memory.key, saved.get(memory.key));
    const portugueseLane = await openLane(t, ctx, { id: 'matrix-pt', userName: MATRIX_USER_PT, corpus: CORPORA['pt-BR'], scope: 'scenario' });
    const written = await writeLane(t, ctx, portugueseLane);
    t.check(`every pt-BR gold memory was saved (a model decision; missing: ${written.missing.join(', ') || 'none'})`, written.missing.length === 0, written.missing);
    await runStrategyRows(t, ctx, [englishLane, portugueseLane]);
  }

  // ---- floors, table, metrics ----
  let uncalibrated = 0;
  const aggs = {};
  for (const [id, run] of runs) {
    aggs[id] = run.agg;
    uncalibrated += checkFloors(t, 'memory', embeddingClass, id, run.config.label, run.agg);
  }
  if (uncalibrated > 0) t.skipCheck('absolute floors', `${uncalibrated} floors are not calibrated yet (lib/quality-cases.mjs FLOORS): this embedding class has no calibration (only the real class does)`);
  const tableRows = [...runs.values()].map((run) => {
    const staging = run.perQuery.find((entry) => entry.kind === 'recency');
    const checklist = run.perQuery.find((entry) => entry.kind === 'importance');
    return [run.config.label, run.agg.n, ...metricCells(run.agg), fixed(kindOf('lexical')(run).hit3), fixed(kindOf('paraphrase')(run).hit5), `${rankIn(staging, 'host-fresh')} / ${rankIn(staging, 'host-stale')}`, `${rankIn(checklist, 'checklist-high')} / ${rankIn(checklist, 'checklist-low')}`, run.resolved ?? ''];
  });
  t.table(`Memory quality matrix (${MEMORY_GOLD.length} gold memories of one transient user, ${MEMORY_QUERIES.length} queries; tiers reached: ${tiersReached.join(', ') || 'unknown'})`, ['Configuration', 'Queries', ...METRIC_COLUMNS.map(([, label]) => label), 'lexical hit@3', 'paraphrase hit@5', 'rank fresh / stale', 'rank importance 5 / 1', 'ranker that ran'], tableRows);
  t.table('Per query: rank of the best gold memory (0 = not returned)', ['Query', 'Kind', ...[...runs.values()].map((run) => run.config.id)], MEMORY_QUERIES.map((query, index) => [query.id, query.kind, ...[...runs.values()].map((run) => run.perQuery[index].ranked.findIndex((key) => query.gold.includes(key)) + 1)]));
  t.metric('matrix', Object.fromEntries([...runs].map(([id, run]) => [id, Object.fromEntries(METRIC_COLUMNS.map(([key]) => [key, round(run.agg[key])]))])));
  t.metric('suggestedFloors', { embeddingClass, margin: 0.1, floors: suggestedFloorsOf(aggs) });
  const leftover = (await user.get('/api/lari/memories')).json ?? [];
  t.note(`The user holds ${leftover.length} memories before the cleanup; every one is deleted at the end of the scenario and the account is deactivated.`);
}

export const scenarios = [
  {
    id: 'quality.rag-matrix',
    title: 'RAG quality matrix on the small ranking corpus: hit@1/3/5, MRR, nDCG@5 and recall@5 for vector, keyword, RRF (k 60/10/1), weighted fusion, heuristic and chat-model reranker, GraphVector; hybrid is not worse than the worse source, the reranker keeps recall, determinism, monotonic final top-k, floors (chat reranker needs a real model; keyword and graph rows need their backends)',
    needs: ['collection:ranking', 'documents:ranking'],
    run: ragMatrix
  },
  {
    id: 'quality.memory-matrix',
    title: 'Memory quality matrix for a transient user: hit@k and MRR for FullText, Vector, ScoreMerge, RecencyImportance, RRF and weighted fusion, final top-k and minimum score, then the five strategies on the tenant policy in English and pt-BR with the strategy that ran asserted and the retrieval-quality report; fresh beats stale, importance raises rank, a paraphrase is found by Vector and not by FullText, near-duplicates, determinism (real model: about 13 small runs, each with several tool calls)',
    needs: [],
    run: memoryMatrix
  }
];
