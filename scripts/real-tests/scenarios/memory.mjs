// Memory: a memory policy bound to an agent that has the memory tools (save_memory, search_memory), a fact stated in one session and
// recalled in another, the user memories API (list, browse, delete one, delete many), the usage ledger of the memory embeddings, the
// graph explorer and the isolation between two users. The agent is the docs assistant of the base data and the policy is
// lari-demo-memory-policy (both persist; a scenario that changes the policy puts it back); every memory the harness saves is deleted again.
// The facts use fixed values (one word and the number 4410): the memories are deleted at the end, so two runs are comparable.
// Memory is the long-term, per-user store: the tools never take a user id from the model.
import { ApiClient } from '../lib/client.mjs';
import { NAMES } from '../fixtures/manifest.mjs';
import { useFixture } from '../lib/fixtures.mjs';
import { createCollection, pickEmbeddingProvider, probeEmbedding, uploadDocument, waitIndexed } from '../lib/rag.mjs';
import { outputText, pick, startRun, toolCalls, usageOf, waitForRun } from '../lib/runs.mjs';
import { clip } from '../lib/util.mjs';

export const suite = 'memory';

const NEEDS = ['agent:docs-assistant', 'memory-policy:docs'];

const S = { memories: [] };
// A fixed number: every fact differs by its word, and the memories are deleted again, so the values are the same on every run.
const rand = () => 4410;

function needChat(t, ctx) {
  const reason = ctx.chatUnavailableReason();
  if (reason) t.requiresRealProvider(reason);
}

/** The docs assistant and the memory policy of the base data. Returns { policy, agent }. */
async function ensureAgent(t, ctx) {
  needChat(t, ctx);
  const policy = (await useFixture(t, ctx, 'memory-policy:docs')).raw;
  const agent = (await useFixture(t, ctx, 'agent:docs-assistant')).raw;
  return { policy, agent };
}

/** One turn: starts a run (new session unless given) and waits for it. */
async function turn(t, ctx, agent, input, sessionId) {
  const started = await startRun(ctx.client, { agent: { name: agent.name }, input, sessionId });
  const done = await waitForRun(ctx.client, started.runId, { timeoutMs: 240_000 });
  t.addRun(started, usageOf(done.events));
  return { ...started, ...done, calls: toolCalls(done.events), text: outputText(done.events, started.runId) };
}

const parse = (text) => {
  try {
    return JSON.parse(text);
  } catch {
    return null;
  }
};

/** The save_memory calls of a turn that succeeded, with the memory id the tool returned. */
const savedBy = (run) => run.calls.filter((call) => call.name === 'save_memory' && call.isError === false).map((call) => ({ call, result: parse(call.result), memoryId: parse(call.result)?.memoryId })).filter((entry) => entry.memoryId);

/**
 * Asks the agent to remember a fact in a NEW session; retries up to three times when the model does not call the tool (a model
 * decision, not a host fault). Every saved memory is deleted again at the end of the run. Returns { run, saves, attempts }.
 */
async function remember(t, ctx, agent, fact, { min = 1, input = `Please remember this for later: ${fact}` } = {}) {
  let run = null;
  let saves = [];
  let attempts = 0;
  while (attempts < 3 && saves.length < min) {
    attempts++;
    run = await turn(t, ctx, agent, input);
    saves = savedBy(run);
    for (const { memoryId } of saves) {
      if (!S.memories.some((memory) => memory.id === memoryId)) {
        S.memories.push({ id: memoryId, runId: run.runId, sessionId: run.sessionId });
        ctx.defer(`delete memory ${memoryId}`, () => ctx.client.del(`/api/lari/memories/${memoryId}`), { always: true });
      }
    }
  }
  return { run, saves, attempts };
}

const listMine = async (client) => (await client.get('/api/lari/memories', { expect: 200 })).json ?? [];

/** Memories in the own list that were saved by this harness. */
const ours = (list) => list.filter((entry) => S.memories.some((memory) => memory.id === entry.id));

/** A live memory of the harness for the scenarios that need one: the earlier one when it is still listed, else a new one. */
async function ensureMemory(t, ctx, agent) {
  const list = await listMine(ctx.client);
  const live = S.memories.find((memory) => list.some((entry) => entry.id === memory.id));
  if (live) return live;
  const token = `heliotrope-${rand()}`;
  const { saves } = await remember(t, ctx, agent, `my favourite flower colour is ${token}`);
  t.must('the agent saved a memory (save_memory completed)', saves.length > 0, 'no successful save_memory call in 3 attempts');
  const entry = S.memories.find((memory) => memory.id === saves[0].memoryId);
  entry.token = token;
  return entry;
}

export const scenarios = [
  {
    id: 'memory.policy',
    title: 'Memory policy: stored definition, validation, update, bind to an agent, and see it take effect',
    needs: NEEDS,
    async run(t, ctx) {
      needChat(t, ctx);
      const { policy, agent } = await ensureAgent(t, ctx);
      t.addEvidence('policyId', policy.id);
      t.addEvidence('agentId', agent.id);
      t.check('the base policy has an id, the stable name and the tenant', Boolean(policy.id) && policy.name === NAMES.memoryPolicy && Boolean(policy.tenantId), policy);
      const tiers = (policy.config?.activeTiers ?? []).map((tier) => String(tier));
      t.check('the stored policy keeps the tiers FullText and Vector, the top-k values and auto-injection off', tiers.length === 2 && tiers.some((tier) => /full/i.test(tier) || tier === '0') && policy.config.finalTopK === 6 && policy.config.topKPerBackend === 15 && policy.config.autoInjectIntoContext === false, policy.config);
      // The update below changes the base policy: it is put back to its manifest definition whatever happens.
      ctx.defer('restore the base memory policy', () => ctx.fixtures.restore('memory-policy:docs'), { always: true });
      const fetched = (await ctx.client.get(`/api/admin/memory/policies/${policy.id}`, { expect: 200 })).json;
      t.check('GET returns the policy', fetched?.id === policy.id && fetched.name === policy.name, fetched);
      const list = (await ctx.client.get('/api/admin/memory/policies', { expect: 200 })).json ?? [];
      t.check('the list holds the policy', list.some((item) => item.id === policy.id), list.map((item) => item.name));

      // Validation: the messages the Memory policies screen shows.
      const bad = async (name, body, pattern, status = 400) => {
        const response = await ctx.client.post('/api/admin/memory/policies', body);
        if (response.status === 201) await ctx.client.del(`/api/admin/memory/policies/${response.json.id}`);
        t.check(`validation: ${name} is refused with ${status} and a message`, response.status === status && pattern.test(response.json?.message ?? ''), `HTTP ${response.status} ${response.text.slice(0, 160)}`);
      };
      await bad('an empty name', { name: ' ' }, /policy name/i);
      await bad('a duplicate name', { name: policy.name.toUpperCase() }, /already exists/i, 409);
      await bad('an unknown tier', { name: ctx.tmp('bad-tier'), config: { activeTiers: ['Telepathy'] } }, /unknown memory tier/i);
      await bad('a top-k of 0', { name: ctx.tmp('bad-topk'), config: { finalTopK: 0 } }, /FinalTopK/i);
      await bad('a minimum score above 1', { name: ctx.tmp('bad-score'), config: { minScore: 1.5 } }, /MinScore/i);

      // Update keeps the id and changes the config; the agent keeps resolving the same id.
      const updated = await ctx.client.put(`/api/admin/memory/policies/${policy.id}`, { name: policy.name, description: 'Updated by the harness.', config: { activeTiers: ['FullText', 'Vector'], finalTopK: 7, topKPerBackend: 15, autoInjectIntoContext: false } }, { expect: 200 });
      t.check('the update changed the final top-k and the description and kept the id', updated.json?.id === policy.id && updated.json.config?.finalTopK === 7 && updated.json.description === 'Updated by the harness.', updated.json);

      // Binding: the agent carries the policy id; an unknown id is refused.
      const agentRow = ((await ctx.client.get('/api/admin/agents', { expect: 200 })).json ?? []).find((item) => item.id === agent.id);
      t.check('the agent is bound to the policy (memoryPolicyId)', agentRow?.memoryPolicyId === policy.id, agentRow?.memoryPolicyId);
      t.check('the agent has the memory tools', ['save_memory', 'search_memory'].every((name) => (agentRow?.toolNames ?? []).includes(name)), agentRow?.toolNames);
      const unknown = await ctx.client.post('/api/admin/agents', { name: ctx.tmp('memory-unbound'), description: 'x', systemPrompt: 'x', chatClientName: ctx.provider.name, modelId: ctx.model, isEnabled: true, toolNames: [], knowledgeBases: [], memoryPolicyId: '00000000-0000-7000-8000-000000000001' });
      if ([200, 201].includes(unknown.status)) await ctx.client.del(`/api/admin/agents/${unknown.json.id}`);
      t.check('binding a policy id that does not exist is refused with 400 and a message', unknown.status === 400 && /policies do not exist/i.test(unknown.json?.message ?? ''), `HTTP ${unknown.status} ${unknown.text.slice(0, 160)}`);

      // Effect: the tool reports the config the runtime resolved for the agent (search_memory returns it with its results).
      const tea = `lapsang-${rand()}`;
      const fact = `my favourite tea is ${tea}`;
      const { run, saves } = await remember(t, ctx, agent, fact);
      t.must('the agent saved a memory', saves.length > 0, 'no successful save_memory call in 3 attempts');
      t.addEvidence('runId', run.runId);
      const probe = await turn(t, ctx, agent, 'What is my favourite tea? Search your memory first.');
      const search = probe.calls.find((call) => call.name === 'search_memory' && call.isError === false);
      const config = parse(search?.result)?.config;
      t.check('the search_memory result carries the config of the bound policy (FullText and Vector, final top-k 7)', Boolean(config) && config.finalTopK === 7 && (config.activeTiers ?? []).includes('Vector') && (config.activeTiers ?? []).includes('FullText'), search ? clip(search.result, 300) : probe.calls.map((call) => `${call.name}:${call.isError}`));
    }
  },
  {
    id: 'memory.remember-across-sessions',
    title: 'A fact stated in one session is recalled in a NEW session (save_memory, search_memory, real model)',
    needs: NEEDS,
    async run(t, ctx) {
      const { agent } = await ensureAgent(t, ctx);
      const token = `vermilion-${rand()}`;
      const { run, saves, attempts } = await remember(t, ctx, agent, `my favourite colour is ${token}`, { input: `Please remember this for later: my favourite colour is ${token}.` });
      t.metric('saveAttempts', attempts);
      t.must('run 1 completed and the agent called save_memory successfully', run?.state === 'Completed' && saves.length > 0, `${run?.state}: ${run?.terminal?.message ?? ''} ${run?.calls?.map((call) => `${call.name}:${call.isError}`)}`);
      t.addEvidence('runId', run.runId);
      const saved = saves[0];
      const stored = S.memories.find((memory) => memory.id === saved.memoryId);
      if (stored) stored.token = token;
      t.check('the save_memory result carries the memory id, the session and the category', Boolean(saved.memoryId) && saved.result.saved === true && pick(saved.result, 'sessionId') === run.sessionId, saved.result);
      t.realCheck('the memory content stores the exact value', JSON.stringify(saved.call.args ?? {}).includes(token), saved.call.args);

      // Run 2: a different session, so nothing of run 1 is in the conversation.
      let recall = null;
      let answered = false;
      for (let attempt = 1; attempt <= 2 && !answered; attempt++) {
        recall = await turn(t, ctx, agent, 'What is my favourite colour? Search your memory first and quote the stored value exactly.');
        answered = recall.text.includes(token);
      }
      t.must('run 2 completed', recall.state === 'Completed', `${recall.state}: ${recall.terminal?.message ?? ''}`);
      t.check('run 2 started a different session than run 1', recall.sessionId && recall.sessionId !== run.sessionId, { run1: run.sessionId, run2: recall.sessionId });
      const search = recall.calls.find((call) => call.name === 'search_memory');
      t.check('the agent called search_memory and it succeeded', search && search.isError === false, recall.calls.map((call) => `${call.name}:${call.isError}`));
      t.check('the search result returned the memory saved in run 1', search && saved.memoryId && String(search.result).includes(saved.memoryId), search ? clip(search.result, 300) : 'no search_memory call');
      t.realCheck(`the answer of the new session contains the stored value (${token})`, answered, clip(recall.text, 200));
      const hits = parse(search?.result)?.memories ?? [];
      t.check('the memory found has a relevance score between 0 and 1 and a created date', hits.length > 0 && hits.every((hit) => hit.relevance >= 0 && hit.relevance <= 1 && pick(hit, 'createdAt')), hits);
      // Negative: a value nobody stored is not invented.
      const none = await turn(t, ctx, agent, `What is my favourite ${'dragonfruit-' + rand()} setting? Search your memory first.`);
      t.realCheck('a question the memory cannot answer is answered with "I do not know" (no invented value)', /do(?: not|n't) know|no (?:stored|saved|relevant)|not (?:found|stored)/i.test(none.text), clip(none.text, 200));
    }
  },
  {
    id: 'memory.user-memories-api',
    title: 'User memories API: list, browse (admin), delete one, delete many, erase all (guarded); gone afterwards',
    needs: NEEDS,
    async run(t, ctx) {
      const { agent } = await ensureAgent(t, ctx);
      const first = await ensureMemory(t, ctx, agent);
      // Two more memories for the bulk delete: one turn that asks for two separate saves.
      const extra = await remember(t, ctx, agent, 'two facts', { min: 2, input: `Please remember these two facts as two separate memories (call save_memory once for each): fact one, my bicycle is called Tangerine-${rand()}; fact two, my cat is called Biscuit-${rand()}.` });
      const extraIds = extra.saves.map((entry) => entry.memoryId).filter((id) => id !== first.id);
      t.metric('extraMemories', extraIds.length);
      t.must('at least one more memory was saved for the delete checks', extraIds.length >= 1, 'no further save_memory call succeeded in 3 attempts');
      const mine = ctx.me.userId;

      const list = await listMine(ctx.client);
      const row = list.find((entry) => entry.id === first.id);
      t.check('GET /api/lari/memories lists the memory with id, excerpt, createdAt, sessionId and runId', row && row.excerpt && row.createdAt && row.sessionId === first.sessionId && row.runId === first.runId, row);
      t.check('every memory saved by the harness is in the list', [first.id, ...extraIds].every((id) => list.some((entry) => entry.id === id)), list.map((entry) => entry.id));

      const browse = (await ctx.client.get(`/api/lari/memories/browse?sessionId=${encodeURIComponent(first.sessionId)}`, { expect: 200 })).json;
      const browsed = browse.items?.find((item) => item.id === first.id);
      t.check('GET /api/lari/memories/browse (admin) finds the memory by its session, with owner, agent and run', browsed && browsed.userId === mine && browsed.agentId === agent.id && browsed.runId === first.runId && browse.total >= 1, browsed ?? browse);
      t.check('browse reports total, limit, offset and truncated', ['total', 'limit', 'offset', 'truncated'].every((key) => key in browse), Object.keys(browse));
      const byRun = (await ctx.client.get(`/api/lari/memories/browse?runId=${encodeURIComponent(first.runId)}&userId=${encodeURIComponent(mine)}`, { expect: 200 })).json;
      t.check('browse filters by run and user', (byRun.items ?? []).length >= 1 && byRun.items.every((item) => item.runId === first.runId && item.userId === mine), byRun);
      const badLimit = await ctx.client.get('/api/lari/memories/browse?limit=0');
      t.check('browse refuses limit 0 with 400', badLimit.status === 400, `HTTP ${badLimit.status}`);

      // Delete one.
      const one = await ctx.client.del(`/api/lari/memories/${first.id}`);
      t.check('DELETE /api/lari/memories/{id} deletes one memory ({deleted: 1})', one.status === 200 && one.json?.deleted === 1, `HTTP ${one.status} ${one.text.slice(0, 120)}`);
      const again = await ctx.client.del(`/api/lari/memories/${first.id}`);
      t.check('deleting the same memory again is 404', again.status === 404, `HTTP ${again.status}`);
      const afterOne = await listMine(ctx.client);
      t.check('the deleted memory is gone from the list', !afterOne.some((entry) => entry.id === first.id), afterOne.map((entry) => entry.id));
      const browseAfter = (await ctx.client.get(`/api/lari/memories/browse?sessionId=${encodeURIComponent(first.sessionId)}`, { expect: 200 })).json;
      t.check('the deleted memory is gone from browse', !(browseAfter.items ?? []).some((item) => item.id === first.id), browseAfter.items);
      if (first.token) {
        const recall = await turn(t, ctx, agent, 'What is my favourite flower colour? Search your memory first.');
        t.realCheck('a new session no longer recalls the deleted memory', !recall.text.includes(first.token), clip(recall.text, 200));
      }

      // Delete many: the remaining ones, one id that does not exist and an empty request.
      const many = await ctx.client.post('/api/lari/memories/delete', { ids: [...extraIds, 'no-such-memory'] });
      t.check('POST /api/lari/memories/delete deletes the ids it can and counts the others as skipped', many.status === 200 && many.json?.deleted === extraIds.length && many.json.skipped === 1, `HTTP ${many.status} ${many.text.slice(0, 160)}`);
      const empty = await ctx.client.post('/api/lari/memories/delete', { ids: [] });
      t.check('a bulk delete without ids is 400', empty.status === 400, `HTTP ${empty.status}`);
      const afterMany = await listMine(ctx.client);
      t.check('the bulk-deleted memories are gone from the list', !extraIds.some((id) => afterMany.some((entry) => entry.id === id)), afterMany.map((entry) => entry.id));

      // Erase all: only when every memory of this account was saved by this run, never someone's real memories.
      const remaining = await listMine(ctx.client);
      if (remaining.length === 0) {
        const second = await remember(t, ctx, agent, 'erase-all fact', { input: `Please remember this for later: my parking spot is ${rand()}-erase.` });
        t.must('a memory was saved for the erase-all check', second.saves.length > 0, 'no successful save_memory call');
        const mineNow = await listMine(ctx.client);
        if (mineNow.every((entry) => S.memories.some((memory) => memory.id === entry.id))) {
          const erased = await ctx.client.del('/api/lari/memories');
          t.check('DELETE /api/lari/memories erases all memories of the account ({deleted: n})', erased.status === 200 && erased.json?.deleted >= 1, `HTTP ${erased.status} ${erased.text.slice(0, 120)}`);
          t.check('the list is empty afterwards', (await listMine(ctx.client)).length === 0, 'memories left');
        } else t.skipCheck('erase all', 'the account holds memories the harness did not save; the harness never erases those');
      } else t.skipCheck('erase all (DELETE /api/lari/memories)', `the account holds ${remaining.length} memories the harness did not save; the harness never erases those`);
    }
  },
  {
    id: 'memory.usage-ledger',
    title: 'Usage ledger: the embeddings of a memory write and a memory search are counted (purpose MemoryWrite / MemorySearch)',
    needs: NEEDS,
    async run(t, ctx) {
      const { agent } = await ensureAgent(t, ctx);
      const purposes = async () => {
        const report = (await ctx.client.get('/api/admin/analytics/usage', { expect: 200 })).json;
        return Object.fromEntries((report.embeddingByPurpose ?? []).map((row) => [row.purpose, row]));
      };
      const before = await purposes();
      const token = `cobalt-${rand()}`;
      const fact = `my guitar is a ${token}`;
      const { saves } = await remember(t, ctx, agent, fact, { input: `Please remember this for later: ${fact}. Then call search_memory once with the query "my guitar" to confirm it was stored, and tell me what it returned.` });
      t.must('the agent saved a memory', saves.length > 0, 'no successful save_memory call in 3 attempts');
      // The ledger rows are written inside the save and the search; poll until the totals moved.
      let after = before;
      await ctx.until(async () => {
        after = await purposes();
        return Object.entries(after).some(([purpose, row]) => purpose !== 'ChatCompletion' && row.tokens > (before[purpose]?.tokens ?? 0));
      }, { timeoutMs: 20_000, intervalMs: 1000 });
      const grew = (purpose) => (after[purpose]?.tokens ?? 0) - (before[purpose]?.tokens ?? 0);
      const deltas = Object.fromEntries(['MemoryWrite', 'MemorySearch', 'RagIngest', 'RagSearch'].map((purpose) => [purpose, grew(purpose)]));
      t.metric('embeddingTokenDeltas', deltas);
      const memoryBackendUsed = deltas.MemoryWrite + deltas.MemorySearch + deltas.RagIngest + deltas.RagSearch > 0;
      if (!memoryBackendUsed) {
        t.skipCheck('the memory embeddings are counted', 'no embedding tokens were recorded for the save and the search: the Vector tier of the memory did not embed on this host (no vector store or embedding module for the memory)');
        t.skip('the memory vector tier recorded no embedding usage on this host (check the Vector tier: vector store enabled, Rag:DefaultEmbeddingModule set and holding its credential)');
      }
      t.check('the embedding tokens of the memory write were counted in the ledger (tokens grew)', deltas.MemoryWrite > 0, deltas);
      t.check('the embedding tokens of the memory search were counted in the ledger (tokens grew)', deltas.MemorySearch > 0, deltas);
      t.check('the rows carry the purposes MemoryWrite and MemorySearch (not RagIngest / RagSearch)', deltas.MemoryWrite > 0 && deltas.MemorySearch > 0, deltas);
      const reportNow = (await ctx.client.get('/api/admin/analytics/usage', { expect: 200 })).json;
      const mineRow = (reportNow.byUser ?? []).find((row) => row.userId === ctx.me.userId);
      t.check('the memory embeddings are attributed to the account (by-user supporting tokens > 0)', (mineRow?.supporting?.tokens ?? 0) > 0, mineRow);
      const rows = ['MemoryWrite', 'RagIngest'].map((purpose) => after[purpose]).filter(Boolean);
      t.check('the purpose rows say whether the tokens were estimated (estimatedCalls) and have a cost', rows.every((row) => typeof row.estimatedCalls === 'number' || row.estimatedCalls === undefined) && rows.every((row) => row.cost >= 0), rows);
      t.metric('estimatedCallsRagIngest', after.RagIngest?.estimatedCalls ?? null);
    }
  },
  {
    id: 'memory.graph-explorer',
    title: 'Graph explorer (api/admin/graph): summary, entities, entity detail, limits; entity extraction when the host has it on',
    needs: [],
    async run(t, ctx) {
      const provider = pickEmbeddingProvider(ctx);
      if (!provider) t.requiresRealProvider(ctx.args['embedding-module'] ? `the embedding module '${ctx.args['embedding-module']}' is not configured` : 'no embedding-capable provider is configured');
      const summaryResponse = await ctx.client.get('/api/admin/graph/summary');
      if (summaryResponse.status === 501) t.skip('the active graph store does not support exploration (HTTP 501)');
      t.must('the graph summary is readable', summaryResponse.status === 200, `HTTP ${summaryResponse.status} ${summaryResponse.text.slice(0, 160)}`);
      const before = summaryResponse.json;
      t.check('the summary carries entities, relationships, documents, chunks and entityTypes', ['entities', 'relationships', 'documents', 'chunks'].every((key) => Number.isInteger(before[key])) && Array.isArray(before.entityTypes), before);

      // A throwaway collection with a short document full of names. People, organizations, products and locations stay in the graph even when one chunk mentions them (Rag:EntityExtraction:MinMentions only applies to other types).
      const probe = await probeEmbedding(ctx, provider.name);
      if (probe.error) {
        if (/no embedding generator/i.test(probe.error)) t.requiresRealProvider(`the host has no embedding generator for '${provider.name}'`);
        t.must('the embedding size could be measured', false, probe.error);
      }
      const collection = await createCollection(ctx, { name: ctx.tmp('memory-graph'), dimensions: probe.dimensions, module: provider.name, scenario: true });
      t.addEvidence('collectionId', collection.id);
      const content = [
        '# Harbour project', '',
        'Marta Lindqvist leads the Harbour project at Northwind Logistics in Rotterdam. The project stores its documents in Qdrant and its accounts in PostgreSQL.', '',
        'Anders Holm, who works at Northwind Logistics, reviews the Harbour project with Marta Lindqvist every Monday. Northwind Logistics also runs a depot in Antwerp.', ''
      ].join('\n');
      const upload = await uploadDocument(ctx, collection.id, { fileName: 'harbour.md', title: ctx.tmp('harbour.md'), content });
      t.must('the document was accepted', upload.doc, upload.error);
      const indexed = await waitIndexed(ctx, collection.id, { timeoutMs: 180_000, expected: 1 });
      const doc = indexed.docs.find((entry) => entry.id === upload.doc.id);
      t.must('the document is Ready', doc?.status === 'Ready', doc?.error ?? doc?.status);
      // Extraction runs inside the ingestion; give a graph store that writes behind the status a moment.
      let after = before;
      await ctx.until(async () => {
        after = (await ctx.client.get('/api/admin/graph/summary', { expect: 200 })).json;
        return after.chunks > before.chunks;
      }, { timeoutMs: 20_000, intervalMs: 1000 });
      t.metric('graphBefore', before);
      t.metric('graphAfter', after);
      t.check('the summary counts the new document and its chunks', after.documents >= before.documents + 1 && after.chunks >= before.chunks + 1, { before, after });

      const page = await ctx.client.get('/api/admin/graph/entities?limit=10');
      t.check('the entity list answers with items, limit, offset and hasMore', page.status === 200 && Array.isArray(page.json?.items) && page.json.limit === 10 && page.json.offset === 0 && typeof page.json.hasMore === 'boolean', `HTTP ${page.status} ${page.text.slice(0, 160)}`);
      for (const [name, query] of [['limit 0', 'limit=0'], ['limit 101', 'limit=101'], ['offset 10001', 'offset=10001'], ['a query of 101 characters', `q=${'a'.repeat(101)}`], ['a control character in q', 'q=a%01b']]) {
        const response = await ctx.client.get(`/api/admin/graph/entities?${query}`);
        t.check(`validation: ${name} is refused with 400`, response.status === 400, `HTTP ${response.status}`);
      }
      const missing = await ctx.client.get('/api/admin/graph/entities/no-such-entity');
      t.check('an entity id that does not exist is 404', missing.status === 404, `HTTP ${missing.status}`);

      const gained = after.entities - before.entities;
      t.metric('entitiesGained', gained);
      if (gained <= 0) {
        if (t.checks.some((check) => check.status === 'failed')) return;
        t.skip('entity extraction is off on this host (the document was indexed, no entity was extracted): set Rag__EntityExtraction__Enabled=true in ~/.local/state/lari-local/env, then run bash scripts/local-stack.sh update (it adds about one chat call per four chunks), and run this scenario again');
      }

      // Extraction is on: the listing and the summary describe the same graph.
      const all = [];
      for (let offset = 0; offset < 10_000; offset += 100) {
        const chunk = (await ctx.client.get(`/api/admin/graph/entities?limit=100&offset=${offset}`, { expect: 200 })).json;
        all.push(...chunk.items);
        if (!chunk.hasMore) break;
      }
      t.metric('entitiesListed', all.length);
      t.check('the entity listing holds as many entities as the summary counts', all.length === after.entities, { listed: all.length, summary: after.entities });
      t.check('the entity ids in the listing are unique', new Set(all.map((entity) => entity.id)).size === all.length, 'duplicate ids');
      const typeSum = after.entityTypes.reduce((sum, entry) => sum + entry.count, 0);
      if (after.entityTypes.length < 50) t.check('the entity counts per type add up to the entity count', typeSum === after.entities, { typeSum, entities: after.entities, types: after.entityTypes });
      const byType = new Map();
      for (const entity of all) byType.set(entity.type, (byType.get(entity.type) ?? 0) + 1);
      t.check('the listing per type matches the summary per type', after.entityTypes.every((entry) => (byType.get(entry.type) ?? 0) === entry.count) || after.entityTypes.length >= 50, { summary: after.entityTypes, listed: [...byType] });
      const search = (await ctx.client.get('/api/admin/graph/entities?q=northwind&limit=10', { expect: 200 })).json;
      t.check("the entity search finds 'Northwind Logistics' (case-insensitive)", (search.items ?? []).some((entity) => /northwind/i.test(entity.name)), search.items);
      const northwind = (search.items ?? []).find((entity) => /northwind/i.test(entity.name));
      if (northwind) {
        const detail = (await ctx.client.get(`/api/admin/graph/entities/${encodeURIComponent(northwind.id)}`, { expect: 200 })).json;
        t.check('the entity detail has neighbors and sources and the new document is one of the sources', detail.entity?.id === northwind.id && Array.isArray(detail.neighbors) && Array.isArray(detail.sources) && detail.sources.some((source) => source.documentTitle === doc.title || source.documentId === doc.id), detail);
        t.check('the detail totals are at least the number of rows returned', detail.totalNeighbors >= detail.neighbors.length && detail.totalSources >= detail.sources.length, { totalNeighbors: detail.totalNeighbors, totalSources: detail.totalSources });
      }
      t.check('the relationships count grew with the document (entities mentioned together)', after.relationships > before.relationships, { before: before.relationships, after: after.relationships });
    }
  },
  {
    id: 'memory.isolation',
    title: 'Another plain user cannot see, browse or delete the first user memories (needs LARI_TEST_USER2 and LARI_TEST_PASSWORD2)',
    needs: NEEDS,
    async run(t, ctx) {
      const user2 = process.env.LARI_TEST_USER2;
      const password2 = process.env.LARI_TEST_PASSWORD2;
      if (!user2 || !password2) t.skip('a second user is needed: set LARI_TEST_USER2 and LARI_TEST_PASSWORD2 (a plain user of the test tenant)');
      const { agent } = await ensureAgent(t, ctx);
      const second = new ApiClient({ url: ctx.client.url, tenant: ctx.client.tenant, user: user2, password: password2 });
      const me2 = (await second.get('/api/auth/me', { expect: 200 })).json;
      t.must('the second account is a different user', me2.userId && me2.userId !== ctx.me.userId, { first: ctx.me.userId, second: me2.userId });
      t.check('the second account is not an administrator', !(me2.roles ?? []).includes('Administrator'), me2.roles);
      const memory = await ensureMemory(t, ctx, agent);
      const own = await listMine(ctx.client);
      t.must('the first user has the memory', own.some((entry) => entry.id === memory.id), own.map((entry) => entry.id));

      const theirs = await second.get('/api/lari/memories');
      t.check('the second user lists only their own memories: the first user memory is not in the list', theirs.status === 200 && !(theirs.json ?? []).some((entry) => entry.id === memory.id), `HTTP ${theirs.status} ${clip(theirs.json, 200)}`);
      const other = await second.get(`/api/lari/memories?userId=${encodeURIComponent(ctx.me.userId)}`);
      t.check("listing the first user's memories as the second user is 403", other.status === 403, `HTTP ${other.status}`);
      const browse = await second.get('/api/lari/memories/browse');
      t.check('browse (administrators only) is 403 for the second user', browse.status === 403, `HTTP ${browse.status}`);
      const eraseAll = await second.del(`/api/lari/memories?userId=${encodeURIComponent(ctx.me.userId)}`);
      t.check("erasing the first user's memories as the second user is 403", eraseAll.status === 403, `HTTP ${eraseAll.status}`);
      const deleteOne = await second.del(`/api/lari/memories/${memory.id}`);
      t.check("deleting the first user's memory by id as the second user is 404 (it is not theirs to delete)", deleteOne.status === 404, `HTTP ${deleteOne.status}`);
      const deleteMany = await second.post('/api/lari/memories/delete', { ids: [memory.id] });
      t.check("a bulk delete of the first user's memory by the second user deletes nothing", deleteMany.status === 200 && deleteMany.json?.deleted === 0 && deleteMany.json.skipped === 1, `HTTP ${deleteMany.status} ${deleteMany.text.slice(0, 160)}`);
      const still = await listMine(ctx.client);
      t.check('the memory of the first user is still there after the attempts', still.some((entry) => entry.id === memory.id), still.map((entry) => entry.id));

      // The agent runs as the second user: its memory search cannot return the first user's memory.
      const asked = await startRun(second, { agent: { name: agent.name }, input: 'What is my favourite flower colour or my favourite colour? Search your memory first and quote the stored value exactly.' });
      const done = await waitForRun(second, asked.runId, { timeoutMs: 240_000 });
      t.addRun(asked, usageOf(done.events));
      const calls = toolCalls(done.events);
      const text = outputText(done.events, asked.runId);
      const search = calls.find((call) => call.name === 'search_memory');
      t.check("the second user's search_memory never returns the first user's memory id or value", !calls.some((call) => String(call.result ?? '').includes(memory.id)) && !(memory.token && String(search?.result ?? '').includes(memory.token)), search ? clip(search.result, 300) : calls.map((call) => `${call.name}:${call.isError}`));
      t.check("the second user's answer does not contain the first user's stored value", !(memory.token && text.includes(memory.token)) && !/vermilion-\d{4}/.test(text), clip(text, 200));
      t.note(`The run of the second user finished ${done.state}; search_memory ${search ? (search.isError ? 'errored' : 'answered') : 'was not called'}.`);
    }
  }
];
