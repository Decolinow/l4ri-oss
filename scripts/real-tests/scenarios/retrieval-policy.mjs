// Retrieval policies: the RAG search policy templates (/api/admin/rag/policies), what a hybrid search configuration does to the order and
// the number of results (a collection and a policy carry the same HybridSearchConfig), the chunking a policy gives an upload, and the
// effect of a policy bound to an agent. docs/rag/index.md ("Hybrid search and fusion", "Effective search configuration and agent
// policies", "Relevance floor").
//
// The ranking scenario works on the small base collection `lari-demo-ranking` (seven tiny documents, see lib/ranking-corpus.mjs): it
// asserts PROPERTIES of an order (the gold passage in the first three, scores never increase, the same query gives the same order,
// a prefix of a longer list is the shorter list, an importance boost puts a document above its twin, a floor keeps exactly the head of
// the list, a disabled reranker changes nothing) and never an exact score, so a real embedding model and the offline hashed-word
// embeddings of local-echo both pass. A scenario that changes the collection's hybrid settings puts them back (the fixture's restore).
//
// The search-mode scenarios (keyword-modes, reranker, graph-modes) read the candidate lists of the sources first (vector only, keyword only,
// graph only) and then predict every score of the fused list exactly: single-source reciprocal rank fusion is 1/(rrfK+rank), a two-source
// one is the sum, weighted fusion is the min-max normalized score times the weight, the heuristic reranker multiplies by 1 + 0.5 times the
// share of query words found, a chat-model reranker gives 1 - i/n, GraphVector adds 0.10 when both sources found a chunk. They need a
// durable keyword backend (Neo4j) or a graph store; on a host without one the dry run skips and a real run fails, like rag.hybrid-vs-vector.
//
// A policy bound to an agent is applied by `search_knowledge_base` only, which needs a model to call the tool with arguments: that
// scenario needs a real provider (3 small runs). The admin search preview ignores agent policies (it uses the collection's configuration).
import { useFixture } from '../lib/fixtures.mjs';
import { GRAPH_PHRASE, IMPORTANCE_QUESTION, KEYWORD_QUESTION, NONSENSE_QUESTION, RANKING_DOCS, RANKING_HYBRID, RANKING_QUESTIONS } from '../lib/ranking-corpus.mjs';
import { VALID_HYBRID, allDistinct, allDistinctScores, chatRerankScores, closeTo, expectedRrf, expectedWeighted, floorAbove, floorKeeping, heuristicBoost, invalidRagPolicies, isNonIncreasing, isPrefixOf, keysAtScore, orderByScore, orderOf, rankOfTitle, rrfRankScores, sameMembers, scoresClose, scoresOf, withinUnion } from '../lib/policy-cases.mjs';
import { createCollection, listDocuments, pickEmbeddingProvider, probeEmbedding, searchCollection, uploadDocument, waitIndexed } from '../lib/rag.mjs';
import { outputText, startRun, toolCalls, usageOf, waitForRun } from '../lib/runs.mjs';
import { clip } from '../lib/util.mjs';

export const suite = 'retrieval-policy';

const messageOf = (response) => response.json?.message ?? response.text ?? '';
const NEEDS_RANKING = ['collection:ranking', 'documents:ranking'];

/** The base ranking collection (raw record) once its seven documents are indexed. */
async function rankingBase(t, ctx) {
  const collection = await useFixture(t, ctx, 'collection:ranking');
  const documents = await useFixture(t, ctx, 'documents:ranking');
  if ((documents.ready ?? 0) < 7) t.skip(`the ranking corpus is not indexed (${documents.ready ?? 0}/7 documents ready): run --seed`);
  t.addEvidence('collectionId', collection.id);
  return collection.raw;
}

/** Replaces the hybrid search settings of the base ranking collection (the other fields stay as registered). */
const putHybrid = (ctx, raw, hybridSearch) => ctx.client.put(`/api/admin/rag/collections/${raw.id}`, {
  name: raw.name, description: raw.description, embeddingDimensions: raw.embeddingDimensions, isEnabled: true, hybridSearch,
  queryLogEnabled: raw.queryLogEnabled, embeddingModuleName: raw.embeddingModuleName, embeddingModel: raw.embeddingModel
});

const ids = (results) => orderOf(results);

const BASE_HYBRID = { vectorEnabled: true, keywordEnabled: false, graphEnabled: false, fusionType: 'ReciprocalRankFusion', rrfK: 60, maxResults: 7, minScore: null, rerankerEnabled: false };
const KEYWORD_ONLY = { vectorEnabled: false, keywordEnabled: true };

/**
 * A function that gives the title of a result. A vector result carries its title; a result only the graph found carries a document id and
 * no title (the graph keeps chunks, not document metadata), so the titles of the collection's documents are read once.
 */
async function titleResolver(ctx, raw) {
  const byId = new Map((await listDocuments(ctx, raw.id)).map((doc) => [String(doc.id), doc.title]));
  return (result) => result.metadata?.title ?? byId.get(String(result.metadata?.documentId)) ?? null;
}

/** The 1-based rank of the first result with the title (through the resolver), or 0. */
const rankByTitle = (resolve, results, title) => results.findIndex((result) => resolve(result) === title) + 1;

/** Sets the hybrid settings of the base ranking collection and searches it; the answer must be 200. Returns the results. */
async function configuredSearch(t, ctx, raw, label, extra, question, limit = 7) {
  const put = await putHybrid(ctx, raw, { ...BASE_HYBRID, ...extra });
  t.must(`the collection accepts ${label}`, put.status === 200, `HTTP ${put.status} ${clip(messageOf(put), 200)}`);
  const found = await searchCollection(ctx, raw.id, question, limit);
  t.must(`the search under ${label} answers`, !found.error, found.error);
  return found.results;
}

/**
 * True when the host accepts a keyword-only configuration (a durable keyword backend is registered). On a host without one a dry run
 * skips the check and a real run fails it (the keyword backend is part of the product), like rag.hybrid-vs-vector.
 */
async function keywordAvailable(t, ctx, raw, what) {
  const put = await putHybrid(ctx, raw, { ...BASE_HYBRID, ...KEYWORD_ONLY });
  if (put.status === 200) return true;
  const reason = `the host refused the keyword source (HTTP ${put.status}: ${clip(messageOf(put), 140)}); it needs a durable keyword backend (Neo4j)`;
  if (ctx.offline) t.skipCheck(what, reason);
  else t.check(what, false, reason);
  return false;
}

export const scenarios = [
  {
    id: 'retrieval-policy.rag-policies',
    title: 'RAG policy templates: defaults, validation, update semantics, names, delete, binding to an agent (no model)',
    needs: [],
    async run(t, ctx) {
      const list = async () => (await ctx.client.get('/api/admin/rag/policies', { expect: 200 })).json ?? [];
      const before = (await list()).length;
      const name = ctx.tmp('rp-policy');
      const create = async (body) => {
        const response = await ctx.client.post('/api/admin/rag/policies', body);
        if (response.status === 201 && response.json?.id) ctx.defer(`delete RAG policy ${body.name}`, () => ctx.client.del(`/api/admin/rag/policies/${response.json.id}`));
        return response;
      };

      const minimal = await create({ name: `${name}-defaults` });
      t.must('a policy with only a name is created (201)', minimal.status === 201, `HTTP ${minimal.status} ${clip(messageOf(minimal), 200)}`);
      const defaults = minimal.json;
      t.addEvidence('ragPolicyId', defaults.id);
      const hs = defaults.hybridSearch ?? {};
      t.check('an omitted hybridSearch is the default: vector on, keyword and graph off, RRF with k 60, 5 results, no floor, no reranker', hs.vectorEnabled === true && hs.keywordEnabled === false && hs.graphEnabled === false && /^(ReciprocalRankFusion|0)$/.test(String(hs.fusionType)) && hs.rrfK === 60 && hs.maxResults === 5 && (hs.minScore ?? null) === null && !hs.rerankerEnabled, hs);
      t.check('the query log is on and no chunking is stored by default', defaults.queryLogEnabled === true && (defaults.chunking ?? null) === null, { queryLogEnabled: defaults.queryLogEnabled, chunking: defaults.chunking });
      t.check('the policy has the tenant and who saved it', Boolean(defaults.tenantId) && Boolean(defaults.updatedBy) && Boolean(defaults.updatedAt), defaults);

      const fullBody = {
        name: `${name}-full`, description: '  Weighted search  ',
        hybridSearch: { ...VALID_HYBRID, fusionType: 'WeightedLinear', weightVector: 0.6, weightKeyword: 0.3, weightGraph: 0.1, maxResults: 3, minScore: 0.1, rerankerEnabled: true, rerankerKind: 'Heuristic' },
        chunking: { strategy: 'MarkdownAware', maxTokensPerChunk: 120, overlapTokens: 10, semanticBreakpointPercentile: 0.9 }, queryLogEnabled: false
      };
      const full = await create(fullBody);
      t.must('a policy with every setting is created', full.status === 201, `HTTP ${full.status} ${clip(messageOf(full), 200)}`);
      const stored = full.json;
      t.check('the settings are stored as sent (fusion, weights, cap, floor, reranker, chunking, query log, trimmed description)', /^(WeightedLinear|1)$/.test(String(stored.hybridSearch.fusionType)) && stored.hybridSearch.weightVector === 0.6 && stored.hybridSearch.weightKeyword === 0.3 && stored.hybridSearch.maxResults === 3 && stored.hybridSearch.minScore === 0.1 && stored.hybridSearch.rerankerEnabled === true && /^(Heuristic|1)$/.test(String(stored.hybridSearch.rerankerKind)) && stored.chunking?.maxTokensPerChunk === 120 && stored.chunking?.overlapTokens === 10 && stored.queryLogEnabled === false && stored.description === 'Weighted search', stored);
      const fetched = (await ctx.client.get(`/api/admin/rag/policies/${stored.id}`, { expect: 200 })).json;
      t.check('GET returns what POST stored and the list holds both policies', JSON.stringify(fetched.hybridSearch) === JSON.stringify(stored.hybridSearch) && (await list()).filter((item) => [defaults.id, stored.id].includes(item.id)).length === 2, fetched);

      // Validation: 400 with a message naming the field; nothing is stored.
      const count = (await list()).length;
      for (const entry of invalidRagPolicies(ctx.tmp('rp-bad'))) {
        const response = await ctx.client.post('/api/admin/rag/policies', entry.body);
        if (response.status === 201 && response.json?.id) await ctx.client.del(`/api/admin/rag/policies/${response.json.id}`);
        t.check(`validation: ${entry.label} is refused with 400 and a message`, response.status === 400 && entry.pattern.test(messageOf(response)), `HTTP ${response.status} ${clip(messageOf(response), 160)}`);
      }
      t.check('no refused policy was stored', (await list()).length === count, { before: count, after: (await list()).length });
      const edge = await ctx.client.post('/api/admin/rag/policies', { name: `${name}-edge`, hybridSearch: { ...VALID_HYBRID, maxResults: 20, rrfK: 0.5 } });
      if (edge.status === 201) await ctx.client.del(`/api/admin/rag/policies/${edge.json.id}`);
      t.check('the bounds are inclusive: 20 results and a small positive RrfK are accepted', edge.status === 201, `HTTP ${edge.status} ${clip(messageOf(edge), 160)}`);

      // Names.
      const dup = await ctx.client.post('/api/admin/rag/policies', { name: `${name}-FULL` });
      t.check('a name that exists in another case is refused with 409 (create)', dup.status === 409 && /already exists/i.test(messageOf(dup)), `HTTP ${dup.status} ${clip(messageOf(dup), 160)}`);
      const rename = await ctx.client.put(`/api/admin/rag/policies/${defaults.id}`, { name: `${name}-full` });
      t.check('renaming a policy to a name another one holds is refused with 409 (update)', rename.status === 409 && /already exists/i.test(messageOf(rename)), `HTTP ${rename.status}`);

      // Update: omitted settings keep their value; clearChunking removes the chunking; chunking with clearChunking is a 400.
      const renamed = await ctx.client.put(`/api/admin/rag/policies/${stored.id}`, { name: `${name}-full`, description: 'Renamed only' }, { expect: 200 });
      t.check('an update that sends only the name keeps the hybrid settings, the chunking and the query-log setting', JSON.stringify(renamed.json.hybridSearch) === JSON.stringify(stored.hybridSearch) && renamed.json.chunking?.maxTokensPerChunk === 120 && renamed.json.queryLogEnabled === false && renamed.json.description === 'Renamed only', renamed.json);
      const nullChunking = await ctx.client.put(`/api/admin/rag/policies/${stored.id}`, { name: `${name}-full`, chunking: null }, { expect: 200 });
      t.check('chunking: null keeps the stored chunking', nullChunking.json.chunking?.maxTokensPerChunk === 120, nullChunking.json.chunking);
      const changed = await ctx.client.put(`/api/admin/rag/policies/${stored.id}`, { name: `${name}-full`, hybridSearch: { ...VALID_HYBRID, maxResults: 2 }, queryLogEnabled: true }, { expect: 200 });
      t.check('an update with hybrid settings replaces them (2 results, RRF) and sets the query log', changed.json.hybridSearch.maxResults === 2 && /^(ReciprocalRankFusion|0)$/.test(String(changed.json.hybridSearch.fusionType)) && changed.json.queryLogEnabled === true && changed.json.chunking?.maxTokensPerChunk === 120, changed.json);
      const cleared = await ctx.client.put(`/api/admin/rag/policies/${stored.id}`, { name: `${name}-full`, clearChunking: true }, { expect: 200 });
      t.check('clearChunking: true removes the stored chunking and keeps the rest', (cleared.json.chunking ?? null) === null && cleared.json.hybridSearch.maxResults === 2, cleared.json);
      const unknown = '00000000-0000-7000-8000-00000000abcd';
      t.check('GET, PUT and DELETE of an unknown id are 404', (await ctx.client.get(`/api/admin/rag/policies/${unknown}`)).status === 404 && (await ctx.client.put(`/api/admin/rag/policies/${unknown}`, { name: ctx.tmp('rp-ghost') })).status === 404 && (await ctx.client.del(`/api/admin/rag/policies/${unknown}`)).status === 404, 'status');

      // Binding: an agent names a policy with ragPolicyId; an id that does not exist is refused.
      if (!ctx.provider) t.skipCheck('binding a policy to an agent', 'no model provider module exists on this host (an agent needs one)');
      else {
        const provider = ctx.provider.name;
        const model = ctx.model ?? ctx.provider.defaultModelId ?? 'local-echo-1';
        const bound = await ctx.createAgent('rp-bound', { provider, model, body: { ragPolicyId: stored.id } });
        const row = ((await ctx.client.get('/api/admin/agents', { expect: 200 })).json ?? []).find((agent) => agent.id === bound.id);
        t.check('the agent stores the policy id (ragPolicyId)', row?.ragPolicyId === stored.id, row?.ragPolicyId);
        const ghost = await ctx.client.post('/api/admin/agents', { name: ctx.tmp('rp-ghost-agent'), description: 'x', systemPrompt: 'x', chatClientName: provider, modelId: model, isEnabled: true, toolNames: [], knowledgeBases: [], ragPolicyId: unknown });
        if ([200, 201].includes(ghost.status) && ghost.json?.id) await ctx.client.del(`/api/admin/agents/${ghost.json.id}`);
        t.check('binding a policy id that does not exist is refused with 400 and a message', ghost.status === 400 && /polic/i.test(messageOf(ghost)), `HTTP ${ghost.status} ${clip(messageOf(ghost), 160)}`);
      }

      // Delete.
      const deleted = await ctx.client.del(`/api/admin/rag/policies/${defaults.id}`);
      t.check('DELETE answers 204 and the policy is gone (GET 404, list)', deleted.status === 204 && (await ctx.client.get(`/api/admin/rag/policies/${defaults.id}`)).status === 404 && !(await list()).some((item) => item.id === defaults.id), `HTTP ${deleted.status}`);
      t.check('deleting it again is 404', (await ctx.client.del(`/api/admin/rag/policies/${defaults.id}`)).status === 404, 'status');
    }
  },
  {
    id: 'retrieval-policy.ranking-order',
    title: 'Ranking on the small stable corpus: gold passages, order properties, importance boost, cap, floor, reranker off (collection settings, no model)',
    needs: NEEDS_RANKING,
    async run(t, ctx) {
      const raw = await rankingBase(t, ctx);
      ctx.defer('restore the hybrid settings of the ranking collection', () => ctx.fixtures.restore('collection:ranking'), { always: true, scenario: true });
      const baseline = await putHybrid(ctx, raw, { vectorEnabled: true, keywordEnabled: false, graphEnabled: false, maxResults: 7, minScore: null });
      t.must('the collection accepts the baseline configuration (vector only, 7 results, no floor)', baseline.status === 200, `HTTP ${baseline.status} ${clip(messageOf(baseline), 200)}`);
      const search = async (question, limit = 7) => {
        const found = await searchCollection(ctx, raw.id, question, limit);
        if (found.error) throw new Error(`search failed: ${found.error}`);
        return found.results;
      };

      // 1. Gold passages and properties of the order, per question.
      let topOne = 0;
      for (const question of RANKING_QUESTIONS) {
        const results = await search(question.question);
        const rank = rankOfTitle(results, question.gold);
        if (rank === 1) topOne++;
        t.check(`gold passage: '${question.gold}' is in the first three results for "${question.id}"`, rank >= 1 && rank <= 3, { rank, titles: results.map((result) => result.metadata?.title) });
        t.check(`properties of the list for "${question.id}": the scores never increase, every score is in 0 to 1, no chunk twice, at most 7 results`, isNonIncreasing(scoresOf(results)) && scoresOf(results).every((score) => score >= 0 && score <= 1) && allDistinct(ids(results)) && results.length <= 7 && results.length >= 3, { scores: scoresOf(results), keys: ids(results) });
        t.check(`citation data for "${question.id}": every result names its document, chunk, title and the vector similarity`, results.every((result) => /^[0-9a-f-]{36}$/i.test(String(result.metadata?.documentId)) && Number.isInteger(Number(result.metadata?.chunkIndex)) && Boolean(result.metadata?.title) && result.metadata?.vectorSimilarity >= 0 && result.metadata?.vectorSimilarity <= 1), results.slice(0, 2).map((result) => result.metadata));
      }
      t.metric('goldAtOne', `${topOne}/${RANKING_QUESTIONS.length}`);

      // 2. Determinism and prefix consistency.
      const first = RANKING_QUESTIONS[0].question;
      const a = await search(first);
      const b = await search(first);
      t.check('the same query gives the same order and the same scores twice', JSON.stringify(ids(a)) === JSON.stringify(ids(b)) && scoresOf(a).every((score, index) => Math.abs(score - scoresOf(b)[index]) < 1e-3), { first: ids(a), second: ids(b) });
      const head = await search(first, 3);
      t.check('a search for 3 returns the first 3 of a search for 7 (the limit cuts the list, it does not reorder it)', head.length === 3 && isPrefixOf(ids(head), ids(a)), { head: ids(head), full: ids(a) });
      const reasked = await search(`  ${first}  `);
      t.check('surrounding white space in the query changes nothing', JSON.stringify(ids(reasked)) === JSON.stringify(ids(a)), ids(reasked));

      // 3. An importance boost puts a document above its twin.
      const twins = await search(IMPORTANCE_QUESTION.question);
      const winner = rankOfTitle(twins, IMPORTANCE_QUESTION.winner);
      const loser = rankOfTitle(twins, IMPORTANCE_QUESTION.loser);
      t.check('of two documents that answer equally well, the one with importance 5 ranks above the one with importance 1', winner >= 1 && loser >= 1 && winner < loser, { winner, loser, titles: twins.map((result) => result.metadata?.title), scores: scoresOf(twins) });

      // 4. The cap (maxResults) is the smaller of the request and the setting, and never reorders.
      const baselineIds = ids(a);
      for (const cap of [1, 2]) {
        const put = await putHybrid(ctx, raw, { vectorEnabled: true, keywordEnabled: false, graphEnabled: false, maxResults: cap, minScore: null });
        t.must(`maxResults ${cap} is accepted`, put.status === 200, `HTTP ${put.status} ${clip(messageOf(put), 160)}`);
        const capped = await search(first, 7);
        t.check(`maxResults ${cap}: a search for 7 returns ${cap} result${cap === 1 ? '' : 's'}, the head of the unrestricted list`, capped.length === cap && isPrefixOf(ids(capped), baselineIds), { got: ids(capped), baseline: baselineIds });
        const smaller = await search(first, 1);
        t.check(`maxResults ${cap}: a search for 1 returns 1`, smaller.length === 1, smaller.length);
      }

      // 5. The relevance floor keeps exactly the head of the list; one above every score removes everything; a negative one removes nothing.
      const scores = scoresOf(a);
      const floor = floorKeeping(scores, 2);
      if (floor === null) t.skipCheck('a floor between the second and the third score', 'the second and third result have the same score: no floor separates them');
      else {
        const put = await putHybrid(ctx, raw, { vectorEnabled: true, keywordEnabled: false, graphEnabled: false, maxResults: 7, minScore: floor });
        t.must('a floor between the second and the third score is accepted', put.status === 200, `HTTP ${put.status} ${clip(messageOf(put), 160)}`);
        const floored = await search(first);
        t.check(`minScore ${floor}: the first two results remain, in the same order`, floored.length === 2 && isPrefixOf(ids(floored), baselineIds), { got: ids(floored), baseline: baselineIds });
      }
      await putHybrid(ctx, raw, { vectorEnabled: true, keywordEnabled: false, graphEnabled: false, maxResults: 7, minScore: floorAbove(scores) });
      t.check('a floor above every score returns no result', (await search(first)).length === 0, 'results');
      await putHybrid(ctx, raw, { vectorEnabled: true, keywordEnabled: false, graphEnabled: false, maxResults: 7, minScore: -1 });
      t.check('a negative floor removes nothing', JSON.stringify(ids(await search(first))) === JSON.stringify(baselineIds), 'order');

      // 6. A disabled reranker changes nothing; the heuristic reranker does not run in the vector-only search (documented).
      for (const [label, extra] of [['a chat-model reranker that is switched off', { rerankerEnabled: false, rerankerKind: 'ChatModel' }], ['the heuristic reranker switched off', { rerankerEnabled: false, rerankerKind: 'Heuristic' }], ['the heuristic reranker switched on (vector-only search: the stage does not run)', { rerankerEnabled: true, rerankerKind: 'Heuristic' }]]) {
        const put = await putHybrid(ctx, raw, { vectorEnabled: true, keywordEnabled: false, graphEnabled: false, maxResults: 7, minScore: null, ...extra });
        t.must(`${label} is accepted`, put.status === 200, `HTTP ${put.status} ${clip(messageOf(put), 160)}`);
        const results = await search(first);
        t.check(`${label}: the order and the scores are the baseline`, JSON.stringify(ids(results)) === JSON.stringify(baselineIds) && scoresOf(results).every((score, index) => Math.abs(score - scores[index]) < 1e-3), { got: ids(results), baseline: baselineIds });
      }

      // 7. Invalid settings are refused and the stored ones stay.
      for (const [label, hybrid, pattern] of [['maxResults 0', { vectorEnabled: true, maxResults: 0 }, /MaxResults/i], ['maxResults 21', { vectorEnabled: true, maxResults: 21 }, /MaxResults/i], ['every source off', { vectorEnabled: false, keywordEnabled: false, graphEnabled: false, maxResults: 5 }, /at least one search source/i], ['a negative weight', { vectorEnabled: true, maxResults: 5, weightVector: -1 }, /weights/i]]) {
        const refused = await putHybrid(ctx, raw, hybrid);
        t.check(`validation on the collection: ${label} is refused with 400 and a message`, refused.status === 400 && pattern.test(messageOf(refused)), `HTTP ${refused.status} ${clip(messageOf(refused), 160)}`);
      }
      const live = ((await ctx.client.get('/api/admin/rag/collections', { expect: 200 })).json ?? []).find((item) => item.id === raw.id);
      t.check('the refused updates left the last accepted settings (heuristic reranker on, 7 results)', live?.hybridConfig?.maxResults === 7 && live.hybridConfig.rerankerEnabled === true, live?.hybridConfig);

      // 8. Keyword search is optional: it needs a durable keyword backend.
      const keyword = await putHybrid(ctx, raw, { vectorEnabled: true, keywordEnabled: true, graphEnabled: false, maxResults: 7, minScore: null, fusionType: 'ReciprocalRankFusion', rrfK: 60 });
      if (keyword.status !== 200) t.skipCheck('hybrid search with the keyword source', `the host refused the keyword source (HTTP ${keyword.status}: ${clip(messageOf(keyword), 140)}); it needs a durable keyword backend (Neo4j)`);
      else {
        const fused = await search(RANKING_QUESTIONS[1].question);
        const goldRank = rankOfTitle(fused, RANKING_QUESTIONS[1].gold);
        t.check('RRF with the keyword source: the gold passage is in the first three, the scores never increase, no chunk twice', goldRank >= 1 && goldRank <= 3 && isNonIncreasing(scoresOf(fused)) && allDistinct(ids(fused)), { goldRank, scores: scoresOf(fused), keys: ids(fused) });
        t.check('RRF scores are on their own scale: at most 1/61 per source, so below 0.04 with two sources (not a percentage)', scoresOf(fused).every((score) => score > 0 && score <= 0.04), scoresOf(fused));
        await putHybrid(ctx, raw, { vectorEnabled: true, keywordEnabled: true, graphEnabled: false, maxResults: 7, minScore: null, fusionType: 'WeightedLinear', weightVector: 0.5, weightKeyword: 0.5, weightGraph: 0 });
        const weighted = await search(RANKING_QUESTIONS[1].question);
        t.check('weighted linear fusion: the gold passage is in the first three, the scores never increase and stay within the sum of the weights', rankOfTitle(weighted, RANKING_QUESTIONS[1].gold) >= 1 && rankOfTitle(weighted, RANKING_QUESTIONS[1].gold) <= 3 && isNonIncreasing(scoresOf(weighted)) && scoresOf(weighted).every((score) => score >= 0 && score <= 1.0001), scoresOf(weighted));
      }
      await putHybrid(ctx, raw, RANKING_HYBRID);
    }
  },
  {
    id: 'retrieval-policy.policy-chunking',
    title: 'A RAG policy gives an upload its chunking: smaller chunks, an explicit field wins, an unknown policy is 404 (transient collection)',
    needs: [],
    async run(t, ctx) {
      const provider = pickEmbeddingProvider(ctx);
      if (!provider) t.requiresRealProvider(ctx.args['embedding-module'] ? `the embedding module '${ctx.args['embedding-module']}' is not configured` : 'no embedding-capable provider is configured');
      const probe = await probeEmbedding(ctx, provider.name);
      if (probe.error) {
        if (/no embedding generator/i.test(probe.error)) t.requiresRealProvider(`the host has no embedding generator for '${provider.name}'`);
        t.must('the embedding size could be measured', false, probe.error);
      }
      const collection = await createCollection(ctx, { name: ctx.tmp('rp-chunking'), dimensions: probe.dimensions, module: provider.name, scenario: true });
      t.addEvidence('collectionId', collection.id);
      const makePolicy = async (label, chunking) => {
        const response = await ctx.client.post('/api/admin/rag/policies', { name: ctx.tmp(`rp-chunk-${label}`), chunking });
        t.must(`the ${label} policy is created`, response.status === 201, `HTTP ${response.status} ${clip(messageOf(response), 160)}`);
        ctx.defer(`delete RAG policy ${response.json.name}`, () => ctx.client.del(`/api/admin/rag/policies/${response.json.id}`), { scenario: true });
        return response.json;
      };
      const small = await makePolicy('small', { strategy: 'MarkdownAware', maxTokensPerChunk: 60, overlapTokens: 0, semanticBreakpointPercentile: 0.85 });
      const large = await makePolicy('large', { strategy: 'MarkdownAware', maxTokensPerChunk: 800, overlapTokens: 0, semanticBreakpointPercentile: 0.85 });
      // One section of long paragraphs. The Markdown-aware chunker starts a new chunk at every heading, so a text of many small sections gives one chunk per section whatever the limit is; the limit only counts inside a section. Each paragraph is about 75 tokens (over 60, so the small policy splits it) and the 8 together stay near 600 tokens (under 800, so the large policy keeps one chunk).
      const paragraph = (index) => `Entry ${index}: the lighthouse keeper logs the tide, the wind and the passing ships every morning, repairs the lamp after storms, walks the gallery at dusk to check the glass, and reports each season to the harbour office in writing so that the charts of the coast stay current for every captain who sails past.`;
      const content = `# Harbour log\n\n${Array.from({ length: 8 }, (_, index) => paragraph(index + 1)).join('\n\n')}\n`;
      const upload = async (policy, fields = {}) => {
        const response = await uploadDocument(ctx, collection.id, { fileName: 'harbour-log.md', title: ctx.tmp('rp-chunking.md'), content, replace: true, fields: { ...(policy ? { PolicyId: policy.id } : {}), ...fields } });
        t.must(`the upload is accepted (${policy ? `policy ${policy.name}` : 'no policy'}${fields.MaxTokensPerChunk ? `, MaxTokensPerChunk ${fields.MaxTokensPerChunk}` : ''})`, Boolean(response.doc), `HTTP ${response.status} ${response.error}`);
        const state = await waitIndexed(ctx, collection.id, { timeoutMs: 180_000, expected: 1 });
        const doc = state.docs.find((entry) => entry.title === ctx.tmp('rp-chunking.md') && entry.status !== 'Deleting');
        t.must('the document is Ready', doc?.status === 'Ready', doc?.error ?? doc?.status);
        return doc.chunkCount;
      };

      const withSmall = await upload(small);
      const withLarge = await upload(large);
      t.metric('chunks', { small: withSmall, large: withLarge });
      t.check('the policy with 60-token chunks makes more chunks of the same text than the one with 800-token chunks', withSmall >= 8 && withLarge === 1 && withSmall > withLarge, { small: withSmall, large: withLarge });
      const explicit = await upload(small, { MaxTokensPerChunk: 800, Strategy: 'MarkdownAware', OverlapTokens: 0 });
      t.check('an explicit chunk size in the request wins over the policy (same chunk count as the large policy)', explicit === withLarge, { explicit, large: withLarge });
      const again = await upload(small);
      t.check('uploading again with the small policy gives the first count (the chunking is a function of the options, not of history)', again === withSmall, { again, small: withSmall });

      // An unknown policy is refused before anything is indexed.
      const ghost = await uploadDocument(ctx, collection.id, { fileName: 'ghost.md', title: ctx.tmp('rp-ghost.md'), content: '# Ghost\n\nNever indexed.\n', fields: { PolicyId: '00000000-0000-7000-8000-00000000abcd' } });
      t.check('an unknown policy id answers 404 with the code rag_policy_not_found and creates nothing', ghost.status === 404 && ghost.response.json?.code === 'rag_policy_not_found' && !(await ctx.client.get(`/api/admin/rag/collections/${collection.id}/documents`)).json.some((doc) => doc.title === ctx.tmp('rp-ghost.md')), `HTTP ${ghost.status} ${clip(ghost.response.text, 200)}`);
    }
  },
  {
    id: 'retrieval-policy.embedding-guard',
    title: 'Embedding change guard: a collection with documents refuses another embedding model (409 rag_embedding_change_refused) and another size; an empty one accepts the model',
    needs: NEEDS_RANKING,
    async run(t, ctx) {
      const raw = await rankingBase(t, ctx);
      const body = (extra) => ({ name: raw.name, description: raw.description, embeddingDimensions: raw.embeddingDimensions, isEnabled: true, hybridSearch: RANKING_HYBRID, queryLogEnabled: raw.queryLogEnabled, embeddingModuleName: raw.embeddingModuleName, embeddingModel: raw.embeddingModel, ...extra });
      const live = async (id) => ((await ctx.client.get('/api/admin/rag/collections', { expect: 200 })).json ?? []).find((item) => item.id === id);

      const model = await ctx.client.put(`/api/admin/rag/collections/${raw.id}`, body({ embeddingModel: 'lari-demo-tmp-other-model' }));
      t.check('another embedding model on a collection that holds documents is refused with 409 and the code rag_embedding_change_refused', model.status === 409 && model.json?.code === 'rag_embedding_change_refused' && /embedding|document/i.test(messageOf(model)), `HTTP ${model.status} ${clip(model.text, 240)}`);
      const size = await ctx.client.put(`/api/admin/rag/collections/${raw.id}`, body({ embeddingDimensions: raw.embeddingDimensions + 1 }));
      t.check('another embedding size is refused with 400 and a message (it cannot be changed after creation)', size.status === 400 && /cannot be changed/i.test(messageOf(size)), `HTTP ${size.status} ${clip(messageOf(size), 160)}`);
      const unchanged = await live(raw.id);
      t.check('the refused updates left the embedding settings of the collection as they were', unchanged?.embeddingModuleName === raw.embeddingModuleName && (unchanged.embeddingModel ?? null) === (raw.embeddingModel ?? null) && unchanged.embeddingDimensions === raw.embeddingDimensions, unchanged);
      const same = await ctx.client.put(`/api/admin/rag/collections/${raw.id}`, body({}));
      t.check('an update that keeps the embedding settings (and changes nothing else) is accepted', same.status === 200, `HTTP ${same.status} ${clip(messageOf(same), 160)}`);

      // An empty collection has nothing embedded yet: the model may change.
      const provider = pickEmbeddingProvider(ctx);
      if (!provider) t.skipCheck('the model of an empty collection can change', 'no embedding-capable provider is configured');
      else {
        const probe = await probeEmbedding(ctx, provider.name);
        if (probe.error) t.skipCheck('the model of an empty collection can change', `the embedding size could not be measured: ${clip(probe.error, 120)}`);
        else {
          const empty = await createCollection(ctx, { name: ctx.tmp('rp-guard'), dimensions: probe.dimensions, module: provider.name, scenario: true });
          const changed = await ctx.client.put(`/api/admin/rag/collections/${empty.id}`, { name: empty.name, description: empty.description, embeddingDimensions: empty.embeddingDimensions, isEnabled: true, embeddingModuleName: empty.embeddingModuleName, embeddingModel: 'lari-demo-tmp-other-model' });
          t.check('an empty collection accepts another embedding model', changed.status === 200 && changed.json?.embeddingModel === 'lari-demo-tmp-other-model', `HTTP ${changed.status} ${clip(messageOf(changed), 160)}`);
        }
      }
    }
  },
  {
    id: 'retrieval-policy.agent-policy',
    title: 'A RAG policy bound to an agent changes what search_knowledge_base returns: a 1-result cap, a floor above every score (real model, 3 small runs)',
    needs: NEEDS_RANKING,
    async run(t, ctx) {
      const reason = ctx.chatUnavailableReason();
      if (reason || ctx.offline) t.requiresRealProvider(reason ?? 'the offline provider cannot call search_knowledge_base with arguments');
      const raw = await rankingBase(t, ctx);
      const makePolicy = async (label, hybridSearch) => {
        const response = await ctx.client.post('/api/admin/rag/policies', { name: ctx.tmp(`rp-agent-${label}`), hybridSearch: { ...VALID_HYBRID, ...hybridSearch } });
        t.must(`the ${label} policy is created`, response.status === 201, `HTTP ${response.status} ${clip(messageOf(response), 160)}`);
        // Removed at the end of the run, after the agents that name it (cleanups run in reverse order of registration).
        ctx.defer(`delete RAG policy ${response.json.name}`, () => ctx.client.del(`/api/admin/rag/policies/${response.json.id}`));
        return response.json;
      };
      const cap =await makePolicy('cap', { maxResults: 1 });
      const floor = await makePolicy('floor', { maxResults: 5, minScore: 5 });
      const question = RANKING_QUESTIONS[0].question;
      const askFor = async (suffix, policy) => {
        const agent = await ctx.createAgent(suffix, { body: { knowledgeBases: [raw.vectorStoreName], ...(policy ? { ragPolicyId: policy.id } : {}), systemPrompt: `You answer from the knowledge base. For every question call search_knowledge_base exactly once with the collection "${raw.name}" and the question as the query, then answer in one short sentence.` } });
        for (let attempt = 1; attempt <= 2; attempt++) {
          const started = await startRun(ctx.client, { agent: { name: agent.name }, input: question });
          const done = await waitForRun(ctx.client, started.runId, { timeoutMs: 240_000 });
          t.addRun(started, usageOf(done.events));
          const call = toolCalls(done.events).find((entry) => entry.name === 'search_knowledge_base' && entry.isError === false);
          if (call) return { call, text: outputText(done.events, started.runId), passages: (String(call.result).match(/^- rank=\d+;/gm) ?? []).length };
        }
        return null;
      };
      const none = await askFor('rp-agent-none', null);
      const capped = await askFor('rp-agent-cap', cap);
      const floored = await askFor('rp-agent-floor', floor);
      t.must('the model called search_knowledge_base in each run (a model decision, retried once)', Boolean(none && capped && floored), { none: Boolean(none), capped: Boolean(capped), floored: Boolean(floored) });
      t.metric('passages', { none: none.passages, capped: capped.passages, floored: floored.passages });
      t.check('an agent without a policy gets the collection settings: more than one passage (the tool default is 3)', none.passages >= 2, clip(none.call.result, 400));
      t.check('the agent bound to the policy with maxResults 1 gets exactly one passage', capped.passages === 1, clip(capped.call.result, 400));
      t.check('the agent bound to the policy with a floor above every score gets "No relevant information found in the knowledge base."', /No relevant information found in the knowledge base\./.test(String(floored.call.result)) && floored.passages === 0, clip(floored.call.result, 300));
      t.check('the passages are data-only envelopes with a rank, the document id and the title (citation fields)', none.passages > 0 && /rank=1; documentId="[0-9a-f-]{36}"; chunk=\d+; title="[^"]+"/.test(String(none.call.result)), clip(none.call.result, 300));
      t.check('the gold document is among the passages of the unrestricted agent', /title="Refund window"/.test(String(none.call.result)), clip(none.call.result, 300));
    }
  },
  {
    id: 'retrieval-policy.keyword-modes',
    title: 'Search sources and fusion on the ranking collection: keyword only, vector only, reciprocal rank fusion with rrfK, weights, cap and floor, every score predicted from the source lists (needs a durable keyword backend)',
    needs: NEEDS_RANKING,
    async run(t, ctx) {
      const raw = await rankingBase(t, ctx);
      ctx.defer('restore the hybrid settings of the ranking collection', () => ctx.fixtures.restore('collection:ranking'), { always: true, scenario: true });
      const question = KEYWORD_QUESTION.question;
      const titleOf = await titleResolver(ctx, raw);

      // The vector list is the reference the fused lists are compared with.
      const vector = await configuredSearch(t, ctx, raw, 'vector only', {}, question);
      const vectorKeys = ids(vector);
      t.must('a vector-only search returns results (the reference list)', vector.length >= 3, vector.length);
      if (!(await keywordAvailable(t, ctx, raw, 'keyword-only and fused search (the Neo4j keyword backend)'))) return;

      // 1. Keyword only: the vector source is not queried; a single source gives 1/(k+rank).
      const keyword = await configuredSearch(t, ctx, raw, 'keyword only (RRF, k 60)', KEYWORD_ONLY, question);
      const keywordKeys = ids(keyword);
      t.must('the keyword source finds chunks for words of the gold document (it returns results)', keyword.length >= 1, 'no result: the keyword index is empty or not reachable');
      t.check(`keyword only: the gold passage '${KEYWORD_QUESTION.gold}' is in the first two results`, rankByTitle(titleOf, keyword, KEYWORD_QUESTION.gold) >= 1 && rankByTitle(titleOf, keyword, KEYWORD_QUESTION.gold) <= 2, keyword.map(titleOf));
      t.check('keyword only: every score is 1/(60+rank) (a single source: no sum, no similarity)', scoresClose(scoresOf(keyword), rrfRankScores(keyword.length, 60)), scoresOf(keyword));
      t.check('keyword only: no chunk twice', allDistinct(keywordKeys), keywordKeys);
      t.metric('lists', { vector: vector.map(titleOf), keyword: keyword.map(titleOf) });

      // 2. rrfK: the same ranks, other scores, predicted exactly.
      for (const k of [10, 1]) {
        const shifted = await configuredSearch(t, ctx, raw, `keyword only (RRF, k ${k})`, { ...KEYWORD_ONLY, rrfK: k }, question);
        t.check(`rrfK ${k}: the order is the order of k 60 and every score is 1/(${k}+rank)`, JSON.stringify(ids(shifted)) === JSON.stringify(keywordKeys) && scoresClose(scoresOf(shifted), rrfRankScores(shifted.length, k)), { order: ids(shifted), scores: scoresOf(shifted) });
        t.check(`rrfK ${k}: the best score is higher than with k 60 (a smaller k weights the top ranks more)`, scoresOf(shifted)[0] > scoresOf(keyword)[0], { k, best: scoresOf(shifted)[0], k60: scoresOf(keyword)[0] });
      }

      // 3. Words that no document contains: the keyword source returns nothing, the vector source its nearest chunks, the fusion of both the vector list.
      const keywordNonsense = await configuredSearch(t, ctx, raw, 'keyword only, nonsense words', KEYWORD_ONLY, NONSENSE_QUESTION);
      const vectorNonsense = await configuredSearch(t, ctx, raw, 'vector only, nonsense words', {}, NONSENSE_QUESTION);
      t.check('words that occur in no document: the keyword source returns no result, the vector source still returns its nearest chunks', keywordNonsense.length === 0 && vectorNonsense.length > 0, { keyword: keywordNonsense.length, vector: vectorNonsense.length });
      const fusedNonsense = await configuredSearch(t, ctx, raw, 'vector plus keyword, nonsense words', { keywordEnabled: true }, NONSENSE_QUESTION);
      t.check('with an empty keyword source the fusion is the vector list, scored 1/(60+rank) (a missing source adds nothing)', JSON.stringify(ids(fusedNonsense)) === JSON.stringify(ids(vectorNonsense)) && scoresClose(scoresOf(fusedNonsense), rrfRankScores(fusedNonsense.length, 60)), { fused: ids(fusedNonsense), vector: ids(vectorNonsense) });

      // 4. Vector plus keyword under RRF: the score of a chunk is the sum over the sources that hold it, for several values of k.
      for (const k of [60, 10, 1]) {
        const fused = await configuredSearch(t, ctx, raw, `vector plus keyword (RRF, k ${k})`, { keywordEnabled: true, rrfK: k }, question);
        const expected = expectedRrf([vectorKeys, keywordKeys], k);
        const fusedKeys = ids(fused);
        t.check(`RRF k ${k}: every fused chunk comes from the vector or the keyword list`, withinUnion(fusedKeys, vectorKeys, keywordKeys), fusedKeys);
        t.check(`RRF k ${k}: every score is the sum of 1/(${k}+rank) over the sources that hold the chunk (exact)`, fusedKeys.every((key, index) => closeTo(Number(fused[index].score), expected.get(key) ?? NaN)), fused.map((result) => [result.metadata?.title, result.score, expected.get(ids([result])[0])]));
        t.check(`RRF k ${k}: the list is the best ${fused.length} of the expected scores, in order`, scoresClose(scoresOf(fused), [...expected.values()].sort((a, b) => b - a).slice(0, fused.length)), scoresOf(fused));
      }
      if (vectorKeys.some((key) => keywordKeys.includes(key))) {
        const fused = await configuredSearch(t, ctx, raw, 'vector plus keyword (RRF, k 60)', { keywordEnabled: true, rrfK: 60 }, question);
        const both = ids(fused).findIndex((key) => vectorKeys.includes(key) && keywordKeys.includes(key));
        t.check('a chunk found by both sources scores more than 1/61, the best a single source can give', both >= 0 && Number(fused[both].score) > 1 / 61, fused.map((result) => result.score));
      } else t.skipCheck('a chunk found by both sources scores more than a single source', 'the two sources share no chunk for this query');

      // 5. Weighted linear fusion: the weights decide which source orders the list.
      const weightedFor = (weightVector, weightKeyword) => configuredSearch(t, ctx, raw, `weighted linear (vector ${weightVector}, keyword ${weightKeyword})`, { keywordEnabled: true, fusionType: 'WeightedLinear', weightVector, weightKeyword, weightGraph: 0 }, question);
      const vectorWeighted = await weightedFor(1, 0);
      const vectorExpected = expectedWeighted(vectorKeys, scoresOf(vector), 1);
      const vectorWeights = [...new Set([...vectorKeys, ...keywordKeys])].map((key) => vectorExpected.get(key) ?? 0).sort((a, b) => b - a).slice(0, vectorWeighted.length);
      t.check('weights vector 1, keyword 0: every score is the min-max normalized vector score and a keyword-only chunk scores 0 (exact)', ids(vectorWeighted).every((key, index) => closeTo(Number(vectorWeighted[index].score), vectorExpected.get(key) ?? 0)) && scoresClose(scoresOf(vectorWeighted), vectorWeights), vectorWeighted.map((result) => [result.metadata?.title, result.score]));
      t.check('weights vector 1, keyword 0: the first chunk of the vector list is first (or tied for the best score 1)', closeTo(Number(vectorWeighted[0].score), 1) && keysAtScore(vectorWeighted, 1).includes(vectorKeys[0]), { first: ids(vectorWeighted)[0], vectorFirst: vectorKeys[0] });
      const keywordWeighted = await weightedFor(0, 1);
      t.check('weights vector 0, keyword 1: the best score is 1 and the first chunk of the keyword list has it', closeTo(Number(keywordWeighted[0].score), 1) && keysAtScore(keywordWeighted, 1).includes(keywordKeys[0]), { first: ids(keywordWeighted)[0], keywordFirst: keywordKeys[0] });
      t.check('weights vector 0, keyword 1: a chunk that only the vector source found scores 0', keywordWeighted.filter((result) => !keywordKeys.includes(ids([result])[0])).every((result) => closeTo(Number(result.score), 0)), keywordWeighted.map((result) => [result.metadata?.title, result.score]));
      t.metric('weightedFirst', { vector1keyword0: vectorWeighted[0]?.metadata?.title, vector0keyword1: keywordWeighted[0]?.metadata?.title });
      // A weighted score never exceeds the sum of the weights.
      const balanced = await weightedFor(0.6, 0.4);
      t.check('weights 0.6 and 0.4: the scores never increase and stay within 0 to 1 (the sum of the weights)', isNonIncreasing(scoresOf(balanced)) && scoresOf(balanced).every((score) => score >= 0 && score <= 1.000001), scoresOf(balanced));

      // 6. Cap and floor under keyword-only RRF (the scores are known, so the cut is exact).
      for (const cap of [1, 2]) {
        const capped = await configuredSearch(t, ctx, raw, `keyword only, maxResults ${cap}`, { ...KEYWORD_ONLY, maxResults: cap }, question);
        t.check(`maxResults ${cap}: ${cap} result${cap === 1 ? '' : 's'}, the head of the unrestricted keyword list`, capped.length === cap && isPrefixOf(ids(capped), keywordKeys), { got: ids(capped), keyword: keywordKeys });
      }
      const floor = floorKeeping(scoresOf(keyword), 2);
      if (floor === null) t.skipCheck('a floor between the second and the third keyword score', 'the keyword list has fewer than three results');
      else {
        const floored = await configuredSearch(t, ctx, raw, `keyword only, minScore ${floor}`, { ...KEYWORD_ONLY, minScore: floor }, question);
        t.check(`minScore ${floor}: the first two keyword results remain`, floored.length === 2 && isPrefixOf(ids(floored), keywordKeys), { got: ids(floored) });
      }
      const none = await configuredSearch(t, ctx, raw, 'keyword only, a floor above 1/61', { ...KEYWORD_ONLY, minScore: 1 / 61 + 0.001 }, question);
      t.check('a floor above 1/61 removes every result of a single-source RRF list (the best rank scores exactly 1/61: a floor does not measure relevance there)', none.length === 0, none.length);
      await putHybrid(ctx, raw, RANKING_HYBRID);
    }
  },
  {
    id: 'retrieval-policy.reranker',
    title: 'The reranker switched on: the heuristic one multiplies each fused score by its term boost, a chat model re-scores 1 - i/n, kind None and a switch that is off change nothing, an unknown model name is refused (needs a durable keyword backend)',
    needs: NEEDS_RANKING,
    async run(t, ctx) {
      const raw = await rankingBase(t, ctx);
      ctx.defer('restore the hybrid settings of the ranking collection', () => ctx.fixtures.restore('collection:ranking'), { always: true, scenario: true });
      const question = KEYWORD_QUESTION.question;

      // Validation: a chat-model reranker must name a registered chat client (a policy and a collection are checked the same way).
      const ghostName = 'lari-demo-tmp-no-such-chat-client';
      const ghostPolicy = await ctx.client.post('/api/admin/rag/policies', { name: ctx.tmp('rp-rerank-ghost'), hybridSearch: { ...VALID_HYBRID, rerankerEnabled: true, rerankerKind: 'ChatModel', rerankModelId: ghostName } });
      if (ghostPolicy.status === 201 && ghostPolicy.json?.id) await ctx.client.del(`/api/admin/rag/policies/${ghostPolicy.json.id}`);
      t.check('a policy with a chat-model reranker that names an unregistered client is refused with 400 and the list of registered clients', ghostPolicy.status === 400 && /registered chat client/i.test(messageOf(ghostPolicy)) && /Registered clients/i.test(messageOf(ghostPolicy)), `HTTP ${ghostPolicy.status} ${clip(messageOf(ghostPolicy), 200)}`);
      const ghostCollection = await putHybrid(ctx, raw, { ...BASE_HYBRID, rerankerEnabled: true, rerankerKind: 'ChatModel', rerankModelId: ghostName });
      t.check('the same on the collection: 400 with a message', ghostCollection.status === 400 && /registered chat client/i.test(messageOf(ghostCollection)), `HTTP ${ghostCollection.status} ${clip(messageOf(ghostCollection), 200)}`);
      const heuristicName = await ctx.client.post('/api/admin/rag/policies', { name: ctx.tmp('rp-rerank-heuristic'), hybridSearch: { ...VALID_HYBRID, rerankerEnabled: true, rerankerKind: 'Heuristic', rerankModelId: ghostName } });
      if (heuristicName.status === 201 && heuristicName.json?.id) await ctx.client.del(`/api/admin/rag/policies/${heuristicName.json.id}`);
      t.check('the model name is ignored for the heuristic kind (documented): the same name is accepted there', heuristicName.status === 201, `HTTP ${heuristicName.status} ${clip(messageOf(heuristicName), 160)}`);

      if (!(await keywordAvailable(t, ctx, raw, 'the reranker stage (it runs only in a fused search: the Neo4j keyword backend)'))) return;
      const hybrid = { keywordEnabled: true, rrfK: 60 };
      const off = await configuredSearch(t, ctx, raw, 'vector plus keyword, reranker off', { ...hybrid, rerankerEnabled: false }, question);
      t.must('the fused search returns at least two results (the reranker needs two)', off.length >= 2, off.length);
      const offKeys = ids(off);
      const offScore = new Map(offKeys.map((key, index) => [key, Number(off[index].score)]));

      // Heuristic reranker: score = fused score x (1 + 0.5 x the share of the distinct query words found in the passage).
      const on = await configuredSearch(t, ctx, raw, 'the heuristic reranker on', { ...hybrid, rerankerEnabled: true, rerankerKind: 'Heuristic' }, question);
      const onKeys = ids(on);
      t.check('the heuristic reranker keeps the same chunks (it reorders the fused list, it does not reach further down)', sameMembers(onKeys, offKeys), { off: offKeys, on: onKeys });
      const expected = new Map(offKeys.map((key, index) => [key, offScore.get(key) * heuristicBoost(question, off[index].content)]));
      t.check('every score is the fused score times its term boost, predicted from the passage text (exact)', onKeys.every((key, index) => closeTo(Number(on[index].score), expected.get(key) ?? NaN)), on.map((result) => [result.metadata?.title, result.score, expected.get(ids([result])[0])]));
      const ratios = onKeys.map((key, index) => Number(on[index].score) / offScore.get(key));
      t.check('every ratio is between 1 and 1.5 (the boost is bounded) and at least one is above 1 (the query words are in a passage)', ratios.every((ratio) => ratio >= 1 - 1e-9 && ratio <= 1.5 + 1e-9) && ratios.some((ratio) => ratio > 1 + 1e-9), ratios);
      t.check('the scores never increase (the list is sorted by the new score)', isNonIncreasing(scoresOf(on)), scoresOf(on));
      const expectedOrder = orderByScore(offKeys, (key) => expected.get(key));
      if (allDistinctScores([...expected.values()].sort((a, b) => b - a))) t.check('the order is the order of the boosted scores', JSON.stringify(onKeys) === JSON.stringify(expectedOrder), { on: onKeys, expected: expectedOrder });
      else t.skipCheck('the order is the order of the boosted scores', 'two boosted scores tie: the order of a tie is not specified');
      t.metric('rerankerEffect', { orderChanged: JSON.stringify(onKeys) !== JSON.stringify(offKeys), titlesOff: off.map((result) => result.metadata?.title), titlesOn: on.map((result) => result.metadata?.title), ratios: ratios.map((ratio) => Number(ratio.toFixed(4))) });
      const capped = await configuredSearch(t, ctx, raw, 'the heuristic reranker on, maxResults 2', { ...hybrid, rerankerEnabled: true, rerankerKind: 'Heuristic', maxResults: 2 }, question);
      t.check('maxResults 2 with the reranker on: two results (the cap applies before the reranker)', capped.length === 2, capped.length);
      const floor = floorKeeping(scoresOf(on), 2);
      if (floor === null) t.skipCheck('a floor between the second and third reranked score', 'the reranked list has fewer than three results or the second and third tie');
      else {
        const floored = await configuredSearch(t, ctx, raw, `the heuristic reranker on, minScore ${floor}`, { ...hybrid, rerankerEnabled: true, rerankerKind: 'Heuristic', minScore: floor }, question);
        t.check(`minScore ${floor} is compared with the reranked score: the first two reranked results remain`, floored.length === 2 && isPrefixOf(ids(floored), onKeys), { got: ids(floored), reranked: onKeys });
      }

      // Switches that must change nothing.
      for (const [label, extra] of [['the heuristic kind with the switch off', { rerankerEnabled: false, rerankerKind: 'Heuristic' }], ['kind None with the switch on', { rerankerEnabled: true, rerankerKind: 'None' }], ['the chat-model kind with the switch off', { rerankerEnabled: false, rerankerKind: 'ChatModel' }]]) {
        const same = await configuredSearch(t, ctx, raw, label, { ...hybrid, ...extra }, question);
        t.check(`${label}: the order and the scores are those of the search without a reranker`, JSON.stringify(ids(same)) === JSON.stringify(offKeys) && scoresClose(scoresOf(same), scoresOf(off)), { got: ids(same), baseline: offKeys });
      }

      // Chat-model reranker: one model call; whatever order the model picks, the scores are 1 - i/n over the same chunks.
      const reason = ctx.chatUnavailableReason();
      if (reason || ctx.offline) t.skipCheck('the chat-model reranker re-scores the fused list 1 - i/n', reason ?? 'the offline provider cannot rank passages', 'requires-real-provider');
      else {
        const put = await putHybrid(ctx, raw, { ...BASE_HYBRID, ...hybrid, rerankerEnabled: true, rerankerKind: 'ChatModel', rerankModelId: ctx.provider.name });
        if (put.status !== 200) t.skipCheck('the chat-model reranker re-scores the fused list 1 - i/n', `the host refused the chat client '${ctx.provider.name}' as a reranker (HTTP ${put.status}: ${clip(messageOf(put), 160)})`);
        else {
          const found = await searchCollection(ctx, raw.id, question, 7);
          t.must('the search with the chat-model reranker answers', !found.error, found.error);
          const modelKeys = ids(found.results);
          t.check('the chat-model reranker keeps the same chunks', sameMembers(modelKeys, offKeys), { off: offKeys, model: modelKeys });
          t.check(`the scores are exactly 1 - i/${modelKeys.length} (the rank the model gave, not a similarity)`, scoresClose(scoresOf(found.results), chatRerankScores(modelKeys.length)), scoresOf(found.results));
          t.metric('chatModelOrder', { provider: ctx.provider.name, orderChanged: JSON.stringify(modelKeys) !== JSON.stringify(offKeys), titles: found.results.map((result) => result.metadata?.title) });
        }
      }
      await putHybrid(ctx, raw, RANKING_HYBRID);
    }
  },
  {
    id: 'retrieval-policy.graph-modes',
    title: 'The graph source on the ranking collection: graph only finds a verbatim phrase, scores 1/(60+rank) and stays in the collection; GraphVector adds 0.10 when both sources agree and a graph weight of 0 removes it (needs a graph store)',
    needs: NEEDS_RANKING,
    async run(t, ctx) {
      const raw = await rankingBase(t, ctx);
      ctx.defer('restore the hybrid settings of the ranking collection', () => ctx.fixtures.restore('collection:ranking'), { always: true, scenario: true });
      const titleOf = await titleResolver(ctx, raw);
      const summary = await ctx.client.get('/api/admin/graph/summary');
      const graphHolds = summary.status === 200 && Number(summary.json?.chunks ?? 0) > 0;
      const phrase = GRAPH_PHRASE.phrase;
      const graphOnly = { vectorEnabled: false, graphEnabled: true };
      const put = await putHybrid(ctx, raw, { ...BASE_HYBRID, ...graphOnly });
      if (put.status !== 200) {
        t.skipCheck('graph search', `the host refused a graph-only configuration (HTTP ${put.status}: ${clip(messageOf(put), 160)})`);
        return;
      }
      const found = await searchCollection(ctx, raw.id, phrase, 7);
      t.must('the graph-only search answers', !found.error, found.error);
      const graph = found.results;
      if (graph.length === 0) {
        const reason = graphHolds ? 'the graph holds chunks but a search for a verbatim phrase returned nothing' : 'the graph store holds no chunk (summary: no graph store or nothing indexed into it)';
        if (graphHolds && !ctx.offline) t.check(`graph only: a search for the phrase '${phrase}' finds its chunk`, false, reason);
        else t.skipCheck(`graph search for the phrase '${phrase}'`, reason);
        return;
      }
      const graphKeys = ids(graph);
      t.check(`graph only: the phrase '${phrase}' finds the chunk of '${GRAPH_PHRASE.gold}' in the first two results`, rankByTitle(titleOf, graph, GRAPH_PHRASE.gold) >= 1 && rankByTitle(titleOf, graph, GRAPH_PHRASE.gold) <= 2, graph.map((result) => [titleOf(result), result.metadata]));
      t.check('graph only: every score is 1/(60+rank) (the graph gives each match the same raw score, so only the rank counts)', scoresClose(scoresOf(graph), rrfRankScores(graph.length, 60)), scoresOf(graph));
      const known = new Set(RANKING_DOCS.map((doc) => doc.title));
      t.check('graph only: every result is a document of this collection (the graph search is scoped to the collection)', graph.every((result) => known.has(titleOf(result))), graph.map(titleOf));
      const natural = await searchCollection(ctx, raw.id, RANKING_QUESTIONS[2].question, 7);
      t.metric('graphOnlyHits', { phrase: graph.length, naturalQuestion: natural.results.length });

      // GraphVector: normalized vector and graph scores, weights renormalized over the sources that answered, +0.10 for a chunk found by both.
      const vector = await configuredSearch(t, ctx, raw, 'vector only', {}, phrase);
      const vectorKeys = ids(vector);
      const goldInBoth = vectorKeys.some((key) => graphKeys.includes(key));
      const gv = (weightVector, weightGraph) => configuredSearch(t, ctx, raw, `GraphVector (vector ${weightVector}, graph ${weightGraph})`, { graphEnabled: true, fusionType: 'GraphVector', weightVector, weightGraph }, phrase);
      const agreed = await gv(0.7, 0.3);
      t.check('GraphVector: the gold passage is in the first three results and the scores never increase', rankByTitle(titleOf, agreed, GRAPH_PHRASE.gold) >= 1 && rankByTitle(titleOf, agreed, GRAPH_PHRASE.gold) <= 3 && isNonIncreasing(scoresOf(agreed)), agreed.map((result) => [titleOf(result), result.score]));
      if (!goldInBoth) t.skipCheck('GraphVector: the chunk both sources found carries the agreement bonus', 'the vector list does not hold the chunk the graph found');
      else {
        const vectorNorm = expectedWeighted(vectorKeys, scoresOf(vector), 0.7);
        const fits = ids(agreed).every((key, index) => !vectorNorm.has(key) || closeTo(Number(agreed[index].score), vectorNorm.get(key) + (graphKeys.includes(key) ? 0.3 + 0.1 : 0), 1e-6));
        t.check('GraphVector 0.7/0.3: a chunk of the vector list scores 0.7 x its normalized score, plus 0.3 + 0.10 when the graph found it too (exact)', fits, agreed.map((result) => [result.metadata?.title, result.score]));
        t.check('GraphVector: a chunk found by both sources scores above 1, which a single source never does (the agreement bonus is visible)', scoresOf(agreed).some((score) => score > 1 + 1e-9), scoresOf(agreed));
        const noGraphWeight = await gv(1, 0);
        t.check('GraphVector with a graph weight of 0: the graph is ignored, no chunk scores above 1 and the order is the vector order', scoresOf(noGraphWeight).every((score) => score <= 1 + 1e-9) && closeTo(Number(noGraphWeight[0].score), 1) && keysAtScore(noGraphWeight, 1).includes(vectorKeys[0]), noGraphWeight.map((result) => [result.metadata?.title, result.score]));
      }
      await putHybrid(ctx, raw, RANKING_HYBRID);
    }
  }
];
