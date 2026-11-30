// Memory policies and governance: the memory search templates (/api/admin/memory/policies), the tenant ranking policy
// (/api/admin/memory/ranking-policy), the governance policy (/api/admin/memory-policy: enabled, retention) and the audit trail
// (/api/admin/memory-policy/audit). docs/core/budgets-memory-identity.md#search-configuration: an agent-bound template wins over the
// tenant ranking policy, a template that no longer resolves falls through to it, and the audit entry of every search records the
// strategy that was resolved.
//
// No model is needed. What a client can observe of a memory search is the audit entry it writes (the strategy that was resolved, the
// query excerpt, the user), so the effect of a policy is read from there. A search is made without a model call by an ExecuteTool hook of
// a transient agent (`search_memory` with a unique query on RunStarted, the pattern of the hooks suite); the run uses the offline
// local-echo provider when the host has it, else the chat provider of the run with the smallest possible request. A "did not happen"
// check is made only after a positive control proved that the same kind of probe does show up in the audit.
//
// The two scenarios at the end (search-effects, auto-inject) need a model: a memory can only be written by save_memory, which needs a chat
// session (a hook's tool call has none), so a real provider saves four or five memories of the run and the effect of each template option
// is read from what search_memory returns (the memories, their relevance, the resolved config) and from the answer of an agent that has
// no memory tools. Every memory they save is deleted again in a cleanup that also runs with --keep.
//
// Transient objects are named `lari-demo-tmp-mp-*`. The scenarios that change the tenant ranking policy or the governance policy put the
// stored values back in a deferred cleanup that also runs with --keep. They change tenant-wide settings while they run: use a test host.
// A governance policy for one agent (PUT ?agentId=) cannot be deleted over the API; the scenario stores "enabled, no retention" for the
// transient agent at the end, which is what the default is, and says so.
import { ApiError } from '../lib/client.mjs';
import { auditHits, probeHook, probeMarker, triggerPrompt } from '../lib/hook-cases.mjs';
import { floorKeeping, invalidMemoryTemplates, invalidRankingPolicies, isNonIncreasing, isPrefixOf, isRedacted, memoriesOf, parseToolJson, strategyOf } from '../lib/policy-cases.mjs';
import { outputText, startRun, toolCalls, usageOf, waitForRun } from '../lib/runs.mjs';
import { clip } from '../lib/util.mjs';

export const suite = 'memory-policies';

const DATETIME = 'get_current_datetime';
const BASE_RANKING = { strategy: 'ScoreMerge', topKPerBackend: 20, finalTopK: 5, minScore: null, recencyHalfLifeHours: 0, importanceWeight: 0, enableCrossEncoderRerank: false, rerankModelId: null, autoInjectIntoContext: false, autoInjectTokenBudget: null };

/** The chat provider of a probe run: local-echo when the host has it (no tokens), else the provider of the run. */
function runTarget(t, ctx) {
  const local = ctx.providers.find((provider) => provider.name === 'local-echo' && provider.configured);
  if (local) return { provider: local.name, model: local.defaultModelId ?? 'local-echo-1', local: true };
  const reason = ctx.chatUnavailableReason();
  if (reason) t.requiresRealProvider(reason);
  return { provider: ctx.provider.name, model: ctx.model, local: ctx.offline };
}

const messageOf = (response) => response.json?.message ?? response.text ?? '';
const tiersOf = (config) => (config?.activeTiers ?? []).map(String);

/** The audit entries (the witness of a memory search); the scenario ends as skipped when the host has no memory audit. */
async function readAudit(t, ctx, query = '') {
  const response = await ctx.client.get(`/api/admin/memory-policy/audit?limit=500${query}`);
  if (response.status !== 200 || !Array.isArray(response.json)) t.skip(`the memory audit (the only readable effect of a memory search) answered HTTP ${response.status}: this host has no memory service`);
  return response.json;
}

/** Polls until every marker shows up in the audit; returns the entries last read. */
async function waitForMarkers(t, ctx, markers, query = '') {
  let entries = [];
  await ctx.until(async () => {
    entries = await readAudit(t, ctx, query);
    return markers.every((marker) => auditHits(entries, marker).length > 0);
  }, { timeoutMs: 20_000, intervalMs: 1_000 });
  return entries;
}

/** Creates a memory search template (a transient `lari-demo-tmp-mp-*` one) and registers its removal. Returns the response. */
async function createTemplate(ctx, body) {
  const response = await ctx.client.post('/api/admin/memory/policies', body);
  if (response.status === 201 && response.json?.id) ctx.defer(`delete memory template ${body.name}`, () => ctx.client.del(`/api/admin/memory/policies/${response.json.id}`));
  return response;
}

/**
 * A transient agent with a search_memory probe hook (and optionally a bound template), one run, and the audit entry of its search.
 * Returns { agent, run, marker }. The caller reads the audit (so it can wait for several probes at once).
 */
async function probe(t, ctx, target, label, { memoryPolicyId } = {}) {
  const marker = probeMarker(ctx.stamp, `mp-${label}`);
  const hooks = [probeHook({ name: 'probe', eventType: 'RunStarted', marker })];
  let agent;
  try {
    agent = await ctx.createAgent(`mp-${label}`, { provider: target.provider, model: target.model, body: { toolNames: [DATETIME], hooks, ...(memoryPolicyId ? { memoryPolicyId } : {}) } });
  } catch (error) {
    if (error instanceof ApiError) t.must(`the host accepts the probe agent ${label}`, false, error.message);
    throw error;
  }
  const started = await startRun(ctx.client, { agent: { name: agent.name }, input: triggerPrompt(target.local) });
  const done = await waitForRun(ctx.client, started.runId, { timeoutMs: 180_000 });
  t.addRun(started, usageOf(done.events));
  t.must(`the probe run ${label} completed`, done.state === 'Completed', `${done.state}: ${done.terminal?.message ?? ''}`);
  return { agent, marker, calls: toolCalls(done.events) };
}

const strategyOfMarker = (entries, marker) => strategyOf(auditHits(entries, marker)[0]);

// ---- the model-backed effect scenarios ----------------------------------------------------------------------------------------------------
// Five facts that share one word (the search query) and differ in length and in their own label, so a lexical (full-text) search finds
// all of them and the scores of the tier differ.
// The full-text tier scores a memory by the share of the query words it contains, so the five facts below score 0.2, 0.4, 0.6, 0.8 and 1.0 for
// the query: five different relevances, in the order c, b, e, d, a.
const EFFECT_WORD = 'tangerine crate shelf room door';
const EFFECT_FACTS = [
  'tangerine-a: the harness is blue.',
  'tangerine-b: the harness crate is blue and sits on the shelf in room nine.',
  'tangerine-c: the harness crate is blue and sits on the shelf in room nine, behind the door.',
  'tangerine-d: the harness crate is blue.',
  'tangerine-e: the harness crate is blue and sits on the shelf.'
];
const EXPECTED_ORDER = ['tangerine-c', 'tangerine-b', 'tangerine-e', 'tangerine-d', 'tangerine-a'];
const EFFECT_CONFIG = { activeTiers: ['FullText'], strategy: 'ScoreMerge', topKPerBackend: 20, finalTopK: 6, minScore: null, recencyHalfLifeHours: 0, importanceWeight: 0, enableCrossEncoderRerank: false, autoInjectIntoContext: false, autoInjectTokenBudget: null };

/** A real model is needed to write a memory; ends the scenario as requires-real-provider otherwise. */
function needModel(t, ctx) {
  const reason = ctx.chatUnavailableReason();
  if (reason || ctx.offline) t.requiresRealProvider(reason ?? 'the offline provider cannot call save_memory with arguments');
  return { provider: ctx.provider.name, model: ctx.model };
}

/** One run of an agent; returns { calls, text }. */
async function runAgent(t, ctx, agent, input) {
  const started = await startRun(ctx.client, { agent: { name: agent.name }, input });
  const done = await waitForRun(ctx.client, started.runId, { timeoutMs: 240_000 });
  t.addRun(started, usageOf(done.events));
  return { ...started, calls: toolCalls(done.events), text: outputText(done.events, started.runId) };
}

/**
 * Saves the effect facts as memories of the account with a real model (up to three attempts, a model decision) and registers the deletion of
 * every memory. Returns the distinct memory ids.
 */
async function saveEffectFacts(t, ctx, agent, saved) {
  for (let attempt = 1; attempt <= 3 && saved.size < EFFECT_FACTS.length; attempt++) {
    const run = await runAgent(t, ctx, agent, `Save each of these facts as its own memory with one save_memory call per fact, with the text exactly as written:\n${EFFECT_FACTS.map((fact, index) => `${index + 1}. ${fact}`).join('\n')}\nThen reply with the single word done.`);
    for (const call of run.calls.filter((entry) => entry.name === 'save_memory' && entry.isError === false)) {
      const memoryId = parseToolJson(call.result)?.memoryId;
      if (memoryId && !saved.has(memoryId)) {
        saved.add(memoryId);
        ctx.defer(`delete memory ${memoryId}`, () => ctx.client.del(`/api/lari/memories/${memoryId}`), { always: true });
      }
    }
  }
  return saved;
}

/** One search_memory call by the model (up to two attempts). Returns { parsed, memories, config, run } or null. */
async function searchByModel(t, ctx, agent, query, limit = 10) {
  for (let attempt = 1; attempt <= 2; attempt++) {
    const run = await runAgent(t, ctx, agent, `Call search_memory exactly once with the query "${query}" and the limit ${limit}, then reply with the single word done.`);
    const call = run.calls.find((entry) => entry.name === 'search_memory' && entry.isError === false);
    if (call) {
      const parsed = parseToolJson(call.result);
      return { parsed, memories: memoriesOf(parsed), config: parsed?.config ?? null, run };
    }
  }
  return null;
}

export const scenarios = [
  {
    id: 'memory-policies.templates',
    title: 'Memory search templates: create with defaults, validation, name rules, update semantics, delete (no model)',
    needs: [],
    async run(t, ctx) {
      const list = async () => (await ctx.client.get('/api/admin/memory/policies', { expect: 200 })).json ?? [];
      const before = (await list()).length;
      const name = ctx.tmp('mp-template');

      // A template with only a name takes the documented defaults.
      const minimal = await createTemplate(ctx, { name: `${name}-defaults` });
      t.must('a template with only a name is created (201)', minimal.status === 201, `HTTP ${minimal.status} ${clip(messageOf(minimal), 200)}`);
      const defaults = minimal.json;
      t.addEvidence('memoryPolicyId', defaults.id);
      t.check('the template has an id, the tenant, the name and who saved it', Boolean(defaults.id) && Boolean(defaults.tenantId) && defaults.name === `${name}-defaults` && Boolean(defaults.updatedBy) && Boolean(defaults.updatedAt), defaults);
      t.check('an omitted config is the default: FullText tier, ScoreMerge, 20 per backend, 5 final, no floor, no auto-injection', tiersOf(defaults.config).length === 1 && /^(FullText|0)$/.test(tiersOf(defaults.config)[0]) && /^(ScoreMerge|0)$/.test(String(defaults.config.strategy)) && defaults.config.topKPerBackend === 20 && defaults.config.finalTopK === 5 && (defaults.config.minScore ?? null) === null && defaults.config.autoInjectIntoContext === false, defaults.config);

      // A full config round trip.
      const full = await createTemplate(ctx, {
        name: `${name}-full`, description: '  Recency and importance  ',
        config: { activeTiers: ['FullText', 'Vector', 'FullText'], strategy: 'RecencyImportance', topKPerBackend: 11, finalTopK: 4, minScore: 0.2, recencyHalfLifeHours: 48, importanceWeight: 0.5, enableCrossEncoderRerank: false, autoInjectIntoContext: true, autoInjectTokenBudget: 800 }
      });
      t.must('a template with a full config is created', full.status === 201, `HTTP ${full.status} ${clip(messageOf(full), 200)}`);
      const stored = full.json;
      t.check('the description is trimmed and the tier list has no duplicate', stored.description === 'Recency and importance' && tiersOf(stored.config).length === 2, { description: stored.description, tiers: stored.config?.activeTiers });
      t.check('every field of the config is stored as sent', /^(RecencyImportance|1)$/.test(String(stored.config.strategy)) && stored.config.topKPerBackend === 11 && stored.config.finalTopK === 4 && stored.config.minScore === 0.2 && stored.config.recencyHalfLifeHours === 48 && stored.config.importanceWeight === 0.5 && stored.config.autoInjectIntoContext === true && stored.config.autoInjectTokenBudget === 800, stored.config);
      const fetched = (await ctx.client.get(`/api/admin/memory/policies/${stored.id}`, { expect: 200 })).json;
      t.check('GET returns what POST stored', JSON.stringify(fetched.config) === JSON.stringify(stored.config) && fetched.name === stored.name, fetched);
      t.check('the list holds both templates', (await list()).filter((item) => [defaults.id, stored.id].includes(item.id)).length === 2, 'missing');

      // Validation: each case is refused with 400 and a message that names the field; nothing is stored.
      const count = (await list()).length;
      for (const entry of invalidMemoryTemplates(ctx.tmp('mp-bad'))) {
        const response = await ctx.client.post('/api/admin/memory/policies', entry.body);
        if (response.status === 201 && response.json?.id) await ctx.client.del(`/api/admin/memory/policies/${response.json.id}`);
        t.check(`validation: ${entry.label} is refused with 400 and a message`, response.status === 400 && entry.pattern.test(messageOf(response)), `HTTP ${response.status} ${clip(messageOf(response), 160)}`);
      }
      t.check('no refused template was stored', (await list()).length === count, { before: count, after: (await list()).length });

      // Names: unique per tenant, case-insensitive, on create and on update.
      const duplicate = await ctx.client.post('/api/admin/memory/policies', { name: `${name}-FULL` });
      t.check('a name that exists in another case is refused with 400 (create)', duplicate.status === 400 && /already exists/i.test(messageOf(duplicate)), `HTTP ${duplicate.status} ${clip(messageOf(duplicate), 160)}`);
      const rename = await ctx.client.put(`/api/admin/memory/policies/${defaults.id}`, { name: `${name}-full` });
      t.check('renaming a template to a name another one holds is refused with 400 (update)', rename.status === 400 && /already exists/i.test(messageOf(rename)), `HTTP ${rename.status} ${clip(messageOf(rename), 160)}`);

      // Update: the id stays; without a config the stored config stays; with a config, an omitted field is back at its default.
      const renamed = await ctx.client.put(`/api/admin/memory/policies/${stored.id}`, { name: `${name}-full`, description: 'Renamed only' }, { expect: 200 });
      t.check('an update without a config keeps the id and the stored config', renamed.json.id === stored.id && renamed.json.description === 'Renamed only' && JSON.stringify(renamed.json.config) === JSON.stringify(stored.config), renamed.json);
      const partial = await ctx.client.put(`/api/admin/memory/policies/${stored.id}`, { name: `${name}-full`, config: { finalTopK: 9 } }, { expect: 200 });
      t.check('an update with a partial config sets the field sent and puts every omitted field back at its default', partial.json.config.finalTopK === 9 && /^(ScoreMerge|0)$/.test(String(partial.json.config.strategy)) && partial.json.config.topKPerBackend === 20 && (partial.json.config.minScore ?? null) === null && partial.json.config.autoInjectIntoContext === false, partial.json.config);
      t.check('the update is stamped (updatedAt moved on)', Date.parse(partial.json.updatedAt) >= Date.parse(stored.updatedAt), { before: stored.updatedAt, after: partial.json.updatedAt });
      const badUpdate = await ctx.client.put(`/api/admin/memory/policies/${stored.id}`, { name: `${name}-full`, config: { importanceWeight: 3 } });
      t.check('an update with an invalid config is refused with 400 and the stored template is unchanged', badUpdate.status === 400 && (await ctx.client.get(`/api/admin/memory/policies/${stored.id}`)).json?.config?.finalTopK === 9, `HTTP ${badUpdate.status} ${clip(messageOf(badUpdate), 160)}`);

      // Unknown ids and delete.
      const unknown = '00000000-0000-7000-8000-00000000abcd';
      t.check('GET, PUT and DELETE of an unknown id are 404', (await ctx.client.get(`/api/admin/memory/policies/${unknown}`)).status === 404 && (await ctx.client.put(`/api/admin/memory/policies/${unknown}`, { name: ctx.tmp('mp-ghost') })).status === 404 && (await ctx.client.del(`/api/admin/memory/policies/${unknown}`)).status === 404, 'status');
      const deleted = await ctx.client.del(`/api/admin/memory/policies/${defaults.id}`);
      t.check('DELETE answers 204 and the template is gone (GET 404, list)', deleted.status === 204 && (await ctx.client.get(`/api/admin/memory/policies/${defaults.id}`)).status === 404 && !(await list()).some((item) => item.id === defaults.id), `HTTP ${deleted.status}`);
      t.check('deleting it again is 404', (await ctx.client.del(`/api/admin/memory/policies/${defaults.id}`)).status === 404, 'status');
      await ctx.client.del(`/api/admin/memory/policies/${stored.id}`);
      t.check('the tenant holds the templates it held before (the base policy included)', (await list()).length === before, { before, after: (await list()).length });
    }
  },
  {
    id: 'memory-policies.ranking-policy',
    title: 'Tenant ranking policy: round trip, validation, the agent view falls back to the tenant policy (no model)',
    needs: [],
    async run(t, ctx) {
      const read = async (query = '') => ctx.client.get(`/api/admin/memory/ranking-policy${query}`);
      const original = await read();
      t.must('the tenant ranking policy is readable', original.status === 200, `HTTP ${original.status} ${clip(messageOf(original), 160)}`);
      const keep = original.json;
      t.check('the policy has the documented fields and a strategy name', ['strategy', 'topKPerBackend', 'finalTopK', 'recencyHalfLifeHours', 'importanceWeight', 'autoInjectIntoContext', 'updatedAt', 'updatedBy'].every((key) => key in keep) && typeof keep.strategy === 'string', Object.keys(keep));
      const restoreBody = { strategy: keep.strategy, topKPerBackend: keep.topKPerBackend, finalTopK: keep.finalTopK, minScore: keep.minScore ?? null, recencyHalfLifeHours: keep.recencyHalfLifeHours, importanceWeight: keep.importanceWeight, enableCrossEncoderRerank: keep.enableCrossEncoderRerank, rerankModelId: keep.rerankModelId ?? null, autoInjectIntoContext: keep.autoInjectIntoContext, autoInjectTokenBudget: keep.autoInjectTokenBudget ?? null };
      ctx.defer('restore the tenant ranking policy', () => ctx.client.put('/api/admin/memory/ranking-policy', restoreBody), { always: true, scenario: true });

      // Validation: refused with 400, and the stored policy is untouched.
      for (const entry of invalidRankingPolicies(BASE_RANKING)) {
        const response = await ctx.client.put('/api/admin/memory/ranking-policy', entry.body);
        t.check(`validation: ${entry.label} is refused with 400 and a message`, response.status === 400 && entry.pattern.test(messageOf(response)), `HTTP ${response.status} ${clip(messageOf(response), 160)}`);
      }
      const unchanged = (await read()).json;
      t.check('no refused body changed the stored policy', unchanged.strategy === keep.strategy && unchanged.finalTopK === keep.finalTopK && unchanged.topKPerBackend === keep.topKPerBackend, unchanged);

      // Round trip.
      const body = { ...BASE_RANKING, strategy: 'RecencyImportance', topKPerBackend: 33, finalTopK: 7, minScore: 0.15, recencyHalfLifeHours: 72, importanceWeight: 0.25, autoInjectIntoContext: false };
      const put = await ctx.client.put('/api/admin/memory/ranking-policy', body);
      t.must('a valid policy is accepted', put.status === 200, `HTTP ${put.status} ${clip(messageOf(put), 200)}`);
      const stored = (await read()).json;
      t.check('GET returns the policy that PUT stored (strategy as a name, numbers as sent, who and when)', stored.strategy === 'RecencyImportance' && stored.topKPerBackend === 33 && stored.finalTopK === 7 && stored.minScore === 0.15 && stored.recencyHalfLifeHours === 72 && stored.importanceWeight === 0.25 && Boolean(stored.updatedBy) && Boolean(stored.updatedAt), stored);
      const edges = await ctx.client.put('/api/admin/memory/ranking-policy', { ...BASE_RANKING, topKPerBackend: 50, finalTopK: 20, minScore: 0, importanceWeight: 1, recencyHalfLifeHours: 0 });
      t.check('the documented bounds are inclusive: 50 per backend, 20 final, a floor of 0, a weight of 1', edges.status === 200, `HTTP ${edges.status} ${clip(messageOf(edges), 160)}`);
      const highFloor = await ctx.client.put('/api/admin/memory/ranking-policy', { ...BASE_RANKING, minScore: 1 });
      t.check('a floor of exactly 1 is accepted', highFloor.status === 200, `HTTP ${highFloor.status} ${clip(messageOf(highFloor), 160)}`);

      // The agent view: with no override of its own an agent reads the tenant policy (the fallback of the docs).
      const unknownAgent = '00000000-0000-7000-8000-00000000beef';
      const tenantNow = (await read()).json;
      const viaAgent = await read(`?agentId=${unknownAgent}`);
      t.check('an agent without an override of its own sees the tenant policy', viaAgent.status === 200 && viaAgent.json.strategy === tenantNow.strategy && viaAgent.json.finalTopK === tenantNow.finalTopK && viaAgent.json.minScore === tenantNow.minScore, `HTTP ${viaAgent.status} ${clip(viaAgent.json, 200)}`);
      t.note('The agent scoped PUT (?agentId=) is not exercised: a stored row for a transient agent cannot be deleted over the API.');
    }
  },
  {
    id: 'memory-policies.effect',
    title: 'A bound template wins over the tenant ranking policy, an update takes effect, a deleted template falls through (read from the audit, no model)',
    needs: [],
    async run(t, ctx) {
      const target = runTarget(t, ctx);
      await readAudit(t, ctx);
      const original = (await ctx.client.get('/api/admin/memory/ranking-policy', { expect: 200 })).json;
      const restoreBody = { strategy: original.strategy, topKPerBackend: original.topKPerBackend, finalTopK: original.finalTopK, minScore: original.minScore ?? null, recencyHalfLifeHours: original.recencyHalfLifeHours, importanceWeight: original.importanceWeight, enableCrossEncoderRerank: original.enableCrossEncoderRerank, rerankModelId: original.rerankModelId ?? null, autoInjectIntoContext: original.autoInjectIntoContext, autoInjectTokenBudget: original.autoInjectTokenBudget ?? null };
      ctx.defer('restore the tenant ranking policy', () => ctx.client.put('/api/admin/memory/ranking-policy', restoreBody), { always: true, scenario: true });
      const putRanking = (strategy) => ctx.client.put('/api/admin/memory/ranking-policy', { ...BASE_RANKING, strategy });

      // Phase 1: the tenant policy says RecencyImportance, the template says ScoreMerge.
      t.must('the tenant ranking policy is set to RecencyImportance', (await putRanking('RecencyImportance')).status === 200, 'PUT');
      const template = await createTemplate(ctx, { name: ctx.tmp('mp-effect'), config: { activeTiers: ['FullText'], strategy: 'ScoreMerge', finalTopK: 3 } });
      t.must('the template (ScoreMerge) is created', template.status === 201, `HTTP ${template.status} ${clip(messageOf(template), 160)}`);
      t.addEvidence('memoryPolicyId', template.json.id);

      // The agent binds the template by id; an id that does not exist is refused at save.
      const bound1 = await probe(t, ctx, target, 'bound', { memoryPolicyId: template.json.id });
      const unbound1 = await probe(t, ctx, target, 'unbound');
      const agentRow = ((await ctx.client.get('/api/admin/agents', { expect: 200 })).json ?? []).find((agent) => agent.id === bound1.agent.id);
      t.check('the agent stores the template id (memoryPolicyId)', agentRow?.memoryPolicyId === template.json.id, agentRow?.memoryPolicyId);
      const entries1 = await waitForMarkers(t, ctx, [bound1.marker, unbound1.marker]);
      t.check('positive control: both probe searches are in the audit', auditHits(entries1, bound1.marker).length === 1 && auditHits(entries1, unbound1.marker).length === 1, { bound: auditHits(entries1, bound1.marker).length, unbound: auditHits(entries1, unbound1.marker).length });
      const [s1b, s1u] = [strategyOfMarker(entries1, bound1.marker), strategyOfMarker(entries1, unbound1.marker)];
      t.check('the agent with the template resolved the strategy of the template (ScoreMerge), not the tenant one', s1b === 'ScoreMerge', { bound: s1b, unbound: s1u });
      t.check('the agent without a template resolved the tenant ranking policy (RecencyImportance)', s1u === 'RecencyImportance', { bound: s1b, unbound: s1u });
      t.check('the audit entry names the user and is a search entry', auditHits(entries1, bound1.marker).every((entry) => entry.userId === ctx.me.userId), auditHits(entries1, bound1.marker));

      // Phase 2: both policies change: the template (an update with the same id) and the tenant policy.
      t.must('the template is updated to RecencyImportance (same id)', (await ctx.client.put(`/api/admin/memory/policies/${template.json.id}`, { name: template.json.name, config: { activeTiers: ['FullText'], strategy: 'RecencyImportance', finalTopK: 3 } })).status === 200, 'PUT');
      t.must('the tenant ranking policy is set to ScoreMerge', (await putRanking('ScoreMerge')).status === 200, 'PUT');
      const bound2 = await probe(t, ctx, target, 'bound-2', { memoryPolicyId: template.json.id });
      const unbound2 = await probe(t, ctx, target, 'unbound-2');
      const entries2 = await waitForMarkers(t, ctx, [bound2.marker, unbound2.marker]);
      t.check('the updated template takes effect for the agent bound to it (RecencyImportance)', strategyOfMarker(entries2, bound2.marker) === 'RecencyImportance', strategyOfMarker(entries2, bound2.marker));
      t.check('the changed tenant policy takes effect for the agent without a template (ScoreMerge)', strategyOfMarker(entries2, unbound2.marker) === 'ScoreMerge', strategyOfMarker(entries2, unbound2.marker));

      // Phase 3: the template is deleted while the agent still names it: the agent (the same one, run again) falls through to the tenant policy.
      t.must('the template is deleted', (await ctx.client.del(`/api/admin/memory/policies/${template.json.id}`)).status === 204, 'DELETE');
      const rerun = await startRun(ctx.client, { agent: { name: bound2.agent.name }, input: triggerPrompt(target.local) });
      t.addRun(rerun, usageOf((await waitForRun(ctx.client, rerun.runId, { timeoutMs: 180_000 })).events));
      let entries3 = [];
      await ctx.until(async () => { entries3 = await readAudit(t, ctx); return auditHits(entries3, bound2.marker).length >= 2; }, { timeoutMs: 20_000, intervalMs: 1_000 });
      const newest = auditHits(entries3, bound2.marker).sort((a, b) => Date.parse(b.timestamp) - Date.parse(a.timestamp))[0];
      t.check('the agent still names the deleted template: its next search resolves the tenant ranking policy (ScoreMerge), not an error', auditHits(entries3, bound2.marker).length >= 2 && strategyOf(newest) === 'ScoreMerge', { hits: auditHits(entries3, bound2.marker).length, strategy: strategyOf(newest) });
      t.check('binding a template id that does not exist is refused with 400 and a message', (await ctx.client.post('/api/admin/agents', { name: ctx.tmp('mp-unbound-id'), description: 'x', systemPrompt: 'x', chatClientName: target.provider, modelId: target.model, isEnabled: true, toolNames: [], knowledgeBases: [], memoryPolicyId: '00000000-0000-7000-8000-000000000001' }).then(async (response) => {
        if ([200, 201].includes(response.status) && response.json?.id) await ctx.client.del(`/api/admin/agents/${response.json.id}`);
        return response.status === 400 && /policies do not exist/i.test(messageOf(response));
      })), 'HTTP status');
    }
  },
  {
    id: 'memory-policies.governance',
    title: 'Memory governance: enabled and retention (validation, round trip), a disabled policy stops searches, per-agent scope, audit per user, erasure redacts the excerpts (no model)',
    needs: [],
    async run(t, ctx) {
      const target = runTarget(t, ctx);
      await readAudit(t, ctx);
      const read = async (query = '') => ctx.client.get(`/api/admin/memory-policy${query}`);
      const before = await read();
      t.must('the governance policy is readable', before.status === 200, `HTTP ${before.status} ${clip(messageOf(before), 160)}`);
      const original = before.json;
      t.check('it has tenantId, isEnabled, retentionDays (a number or null) and who saved it', typeof original.isEnabled === 'boolean' && (original.retentionDays === null || Number.isInteger(original.retentionDays)) && 'tenantId' in original && 'updatedBy' in original, original);
      const restore = () => ctx.client.put('/api/admin/memory-policy', { isEnabled: original.isEnabled, retentionDays: original.retentionDays ?? null });
      ctx.defer('restore the tenant memory governance policy', restore, { always: true, scenario: true });

      // Validation and round trip of the retention window.
      for (const days of [0, -5]) {
        const refused = await ctx.client.put('/api/admin/memory-policy', { isEnabled: true, retentionDays: days });
        t.check(`validation: a retention of ${days} days is refused with 400 and a message`, refused.status === 400 && /RetentionDays/i.test(messageOf(refused)), `HTTP ${refused.status} ${clip(messageOf(refused), 160)}`);
      }
      const put30 = await ctx.client.put('/api/admin/memory-policy', { isEnabled: true, retentionDays: 30 });
      t.check('a retention of 30 days is stored and read back as 30', put30.status === 200 && put30.json.retentionDays === 30 && (await read()).json.retentionDays === 30, `HTTP ${put30.status} ${clip(put30.json, 160)}`);
      const putNull = await ctx.client.put('/api/admin/memory-policy', { isEnabled: true, retentionDays: null });
      t.check('a retention of null turns the expiry off (null)', putNull.status === 200 && (await read()).json.retentionDays === null, `HTTP ${putNull.status}`);
      t.note('The retention sweep itself is a background service of the host (it deletes what is older than the window): it cannot be started or waited for over HTTP, so only what is stored is checked.');
      const enabled = (await ctx.client.put('/api/admin/memory-policy', { isEnabled: true, retentionDays: null }));
      t.must('memory is enabled for the probes', enabled.status === 200 && enabled.json.isEnabled === true, enabled.status);

      // Positive control: a probe search is written to the audit.
      const control = await probe(t, ctx, target, 'gov-control');
      const entries0 = await waitForMarkers(t, ctx, [control.marker]);
      t.must('positive control: a probe search of an enabled tenant is in the audit', auditHits(entries0, control.marker).length === 1, auditHits(entries0, control.marker).length);

      // Tenant-wide disable: the search is refused by policy, so no audit entry exists; enabling again brings the entries back.
      t.must('the tenant policy is disabled', (await ctx.client.put('/api/admin/memory-policy', { isEnabled: false, retentionDays: null })).status === 200, 'PUT');
      const denied = await probe(t, ctx, target, 'gov-denied');
      t.must('the tenant policy is enabled again', (await ctx.client.put('/api/admin/memory-policy', { isEnabled: true, retentionDays: null })).status === 200, 'PUT');
      const back = await probe(t, ctx, target, 'gov-back');
      const entries1 = await waitForMarkers(t, ctx, [back.marker]);
      t.check('while the tenant policy was disabled the probe search left no audit entry (the run itself completed)', auditHits(entries1, denied.marker).length === 0, auditHits(entries1, denied.marker).length);
      t.check('after enabling it again the same kind of probe is in the audit', auditHits(entries1, back.marker).length === 1, auditHits(entries1, back.marker).length);

      // Per-agent scope: one agent disabled, another one still searches.
      const blocked = await probe(t, ctx, target, 'gov-agent-off-warmup');
      const agentOff = await ctx.client.put(`/api/admin/memory-policy?agentId=${blocked.agent.id}`, { isEnabled: false, retentionDays: null });
      t.must('a governance policy can be stored for one agent', agentOff.status === 200 && agentOff.json.agentId === blocked.agent.id && agentOff.json.isEnabled === false, `HTTP ${agentOff.status} ${clip(agentOff.json, 200)}`);
      const agentRead = (await read(`?agentId=${blocked.agent.id}`)).json;
      t.check('GET with the agent id returns the agent policy, GET without it the tenant policy', agentRead.isEnabled === false && agentRead.agentId === blocked.agent.id && (await read()).json.isEnabled === true, agentRead);
      // The blocked agent is run again (same agent, new run): its hook searches under its own policy.
      const rerun = await startRun(ctx.client, { agent: { name: blocked.agent.name }, input: triggerPrompt(target.local) });
      const rerunDone = await waitForRun(ctx.client, rerun.runId, { timeoutMs: 180_000 });
      t.addRun(rerun, usageOf(rerunDone.events));
      const free = await probe(t, ctx, target, 'gov-agent-free');
      const entries2 = await waitForMarkers(t, ctx, [free.marker]);
      const blockedHits = auditHits(entries2, blocked.marker);
      t.check('the agent with its own disabled policy searched only once (the warm-up before the policy), its second run left no entry', blockedHits.length === 1, blockedHits.length);
      t.check('another agent of the same tenant still searches', auditHits(entries2, free.marker).length === 1, auditHits(entries2, free.marker).length);
      const agentOn = await ctx.client.put(`/api/admin/memory-policy?agentId=${blocked.agent.id}`, { isEnabled: true, retentionDays: null });
      t.check('the agent policy is put back to enabled (a stored agent row cannot be deleted over the API: it now says enabled, no retention, which is the default)', agentOn.status === 200 && agentOn.json.isEnabled === true, `HTTP ${agentOn.status}`);
      const rerun2 = await startRun(ctx.client, { agent: { name: blocked.agent.name }, input: triggerPrompt(target.local) });
      t.addRun(rerun2, usageOf((await waitForRun(ctx.client, rerun2.runId, { timeoutMs: 180_000 })).events));
      let hitsNow = 0;
      await ctx.until(async () => { hitsNow = auditHits(await readAudit(t, ctx), blocked.marker).length; return hitsNow >= 2; }, { timeoutMs: 20_000, intervalMs: 1_000 });
      t.check('after the agent policy was enabled again its searches are audited again (a second entry)', hitsNow >= 2, hitsNow);

      // The audit is per tenant and per user, newest first up to the limit.
      const mine = await readAudit(t, ctx, `&userId=${encodeURIComponent(ctx.me.userId)}`);
      t.check('the audit of the harness user holds the probe searches and only entries of that user', auditHits(mine, control.marker).length === 1 && mine.every((entry) => entry.userId === ctx.me.userId), mine.slice(0, 3));
      const someoneElse = await readAudit(t, ctx, '&userId=lari-demo-tmp-nobody');
      t.check('the audit of another user id holds none of them', auditHits(someoneElse, control.marker).length === 0 && someoneElse.every((entry) => entry.userId === 'lari-demo-tmp-nobody'), someoneElse.length);
      const one = await ctx.client.get('/api/admin/memory-policy/audit?limit=1', { expect: 200 });
      const huge = await ctx.client.get('/api/admin/memory-policy/audit?limit=100000', { expect: 200 });
      t.check('limit=1 returns one entry and an oversized limit is capped at 500', one.json.length === 1 && huge.json.length <= 500, { one: one.json.length, huge: huge.json.length });
      t.check('a search entry carries the resolved strategy', auditHits(mine, control.marker).every((entry) => typeof strategyOf(entry) === 'string' && strategyOf(entry).length > 0), auditHits(mine, control.marker));

      // Erasure: when the account holds no memory of its own, erasing "all" redacts the search excerpts of the user (the query is personal data).
      // The redaction cannot be undone, so it runs only when every search entry of the account that is still readable is a probe of this
      // harness (and the list is shorter than its cap, so nothing older hides behind it): the harness never redacts the history of a person.
      const memories = await ctx.client.get('/api/lari/memories');
      const readable = (await readAudit(t, ctx, `&userId=${encodeURIComponent(ctx.me.userId)}`)).filter((entry) => /search/i.test(String(entry.action)) || entry.action === 1);
      const foreign = readable.filter((entry) => !isRedacted(entry) && !String(entry.detail ?? '').includes('lari-demo-tmp-hookprobe-'));
      const totalEntries = (await readAudit(t, ctx, `&userId=${encodeURIComponent(ctx.me.userId)}`)).length;
      if (memories.status !== 200 || (memories.json ?? []).length > 0) {
        t.skipCheck('erasure redacts the search excerpts of the user', `the account holds ${(memories.json ?? []).length} memories; the harness never erases memories it did not save`);
      } else if (foreign.length > 0 || totalEntries >= 500) {
        t.skipCheck('erasure redacts the search excerpts of the user', foreign.length > 0 ? `the account has ${foreign.length} search entries that are not probes of the harness; the redaction cannot be undone and the harness never redacts them` : 'the audit list reached its cap of 500 entries, so older entries of the account may exist that the harness cannot see');
      } else {
        const erased = await ctx.client.del('/api/lari/memories');
        if (erased.status !== 200) t.skipCheck('erasure redacts the search excerpts of the user', `DELETE /api/lari/memories answered HTTP ${erased.status} (${clip(messageOf(erased), 120)})`);
        else {
          t.check('erasing an account with no memory answers {deleted: 0}', erased.json?.deleted === 0, erased.json);
          const after = await readAudit(t, ctx, `&userId=${encodeURIComponent(ctx.me.userId)}`);
          const searches = after.filter((entry) => /search/i.test(String(entry.action)) || entry.action === 1);
          t.check('afterwards every search entry of the user shows [redacted] with deletedAt set, and the probe queries are gone from the audit', searches.length > 0 && searches.every(isRedacted) && auditHits(after, control.marker).length === 0, searches.slice(0, 2));
          t.check('the entries keep who, when and the resolved strategy for traceability', searches.every((entry) => entry.userId === ctx.me.userId && Boolean(entry.timestamp)) && searches.some((entry) => typeof strategyOf(entry) === 'string'), searches.slice(0, 2));
        }
      }
    }
  },
  {
    id: 'memory-policies.search-effects',
    title: 'What a memory search template does to the results: the final top-k cuts the head of the list, a minimum score cuts by relevance, the top-k per backend caps a backend, the tool reports the resolved config (real model, 5 small runs and a save)',
    needs: [],
    async run(t, ctx) {
      const target = needModel(t, ctx);
      await readAudit(t, ctx);
      const template = await createTemplate(ctx, { name: ctx.tmp('mp-effects'), config: EFFECT_CONFIG });
      t.must('the template (full-text tier, final top-k 6) is created', template.status === 201, `HTTP ${template.status} ${clip(messageOf(template), 160)}`);
      t.addEvidence('memoryPolicyId', template.json.id);
      const setConfig = async (label, extra) => {
        const response = await ctx.client.put(`/api/admin/memory/policies/${template.json.id}`, { name: template.json.name, config: { ...EFFECT_CONFIG, ...extra } });
        t.must(`the template accepts ${label}`, response.status === 200, `HTTP ${response.status} ${clip(messageOf(response), 160)}`);
      };
      const agent = await ctx.createAgent('mp-effects', { provider: target.provider, model: target.model, body: { toolNames: ['save_memory', 'search_memory'], memoryPolicyId: template.json.id, systemPrompt: 'You are a precise test assistant. Use the memory tools exactly as the user asks, once per request, and answer with one word.' } });
      const saved = await saveEffectFacts(t, ctx, agent, new Set());
      t.must(`the model saved at least three of the five facts as memories (a model decision, three attempts; ${saved.size} saved)`, saved.size >= 3, saved.size);
      const ask = async (label) => {
        const result = await searchByModel(t, ctx, agent, EFFECT_WORD);
        t.must(`the model called search_memory (${label}; a model decision, retried once)`, Boolean(result), 'no successful search_memory call');
        return result;
      };

      // Baseline: every saved memory comes back (the account holds no other memory with this word), best first.
      const baseline = await ask('final top-k 6');
      const base = baseline.memories;
      t.must('the baseline search returns at least three memories', base.length >= 3, base.length);
      t.check('the baseline search returns saved memories (at least three, never more than were saved: the model may save a fact twice or merge two), best first', base.length <= saved.size && base.length >= 3 && isNonIncreasing(base.map((memory) => memory.relevance)) && base.every((memory) => memory.content.toLowerCase().includes('tangerine')), base.map((memory) => [memory.content.slice(0, 20), memory.relevance]));
      t.check('the tool reports the config the template resolved: the full-text tier, ScoreMerge, final top-k 6', baseline.config?.finalTopK === 6 && (baseline.config.activeTiers ?? []).length === 1 && baseline.config.activeTiers[0] === 'FullText' && baseline.config.strategy === 'ScoreMerge', baseline.config);
      const labelOf = (memory) => (/tangerine-[a-e]/i.exec(memory.content) ?? [''])[0].toLowerCase();
      t.check('the order is the order of the share of query words each fact holds (c, b, e, d, a), whichever of them were saved', JSON.stringify(base.map(labelOf)) === JSON.stringify(EXPECTED_ORDER.filter((label) => base.some((memory) => labelOf(memory) === label))), base.map(labelOf));
      t.metric('baselineRelevance', base.map((memory) => Number(memory.relevance.toFixed(4))));

      // finalTopK 2: the head of the same list.
      await setConfig('a final top-k of 2', { finalTopK: 2 });
      const topTwo = await ask('final top-k 2');
      t.check('a final top-k of 2: two memories, the first two of the baseline in the same order', topTwo.memories.length === 2 && isPrefixOf(topTwo.memories.map((memory) => memory.id), base.map((memory) => memory.id)) && topTwo.config?.finalTopK === 2, { got: topTwo.memories.map((memory) => memory.id), baseline: base.map((memory) => memory.id) });

      // minScore between the second and the third relevance: exactly two remain. A minimum score of 1 keeps only what scores exactly 1.
      await setConfig('a final top-k of 6 again', { finalTopK: 6 });
      const floor = floorKeeping(base.map((memory) => memory.relevance), 2);
      if (floor === null) t.skipCheck('a minimum score between the second and the third relevance keeps exactly two memories', 'the second and third relevance are equal (or fewer than three memories): no floor separates them');
      else {
        await setConfig(`a minimum score of ${floor}`, { minScore: floor });
        const floored = await ask(`minScore ${floor}`);
        t.check(`minScore ${floor}: the first two memories of the baseline remain (the floor is inclusive and applies to the final score)`, floored.memories.length === 2 && isPrefixOf(floored.memories.map((memory) => memory.id), base.map((memory) => memory.id)), floored.memories.map((memory) => [memory.id, memory.relevance]));
      }
      // A minimum score of 1 is the highest the template accepts and it is inclusive: only a memory that scores exactly 1 stays (the fact that holds every query word).
      const perfect = base.filter((memory) => memory.relevance >= 1 - 1e-9).length;
      await setConfig('a minimum score of 1', { minScore: 1 });
      const atOne = await ask('minScore 1');
      t.check(`a minimum score of 1 keeps exactly the ${perfect} memor${perfect === 1 ? 'y' : 'ies'} that score 1 (the floor is inclusive)${perfect === 0 ? ' and the tool answers found false' : ''}`, atOne.memories.length === perfect && (perfect > 0 || atOne.parsed?.found === false), clip(JSON.stringify(atOne.parsed), 200));

      // topKPerBackend 1: the single backend gives one candidate, so one memory comes back whatever the final top-k.
      await setConfig('a top-k per backend of 1', { minScore: null, topKPerBackend: 1 });
      const perBackend = await ask('top-k per backend 1');
      t.check('a top-k per backend of 1 (one backend) returns one memory, the best of the baseline, although the final top-k is 6', perBackend.memories.length === 1 && perBackend.memories[0].id === base[0].id, perBackend.memories.map((memory) => memory.id));

      // The audit entry of a search records the resolved strategy of every one of these searches.
      const entries = await readAudit(t, ctx, `&userId=${encodeURIComponent(ctx.me.userId)}`);
      const searches = entries.filter((entry) => /search/i.test(String(entry.action)) || entry.action === 1).filter((entry) => String(entry.detail ?? '').toLowerCase() === EFFECT_WORD);
      t.check('the audit holds the model searches for the word, each with the resolved strategy', searches.length >= 3 && searches.every((entry) => strategyOf(entry) === 'ScoreMerge'), searches.length);
    }
  },
  {
    id: 'memory-policies.auto-inject',
    title: 'Automatic recall: with auto-injection on an agent that has no memory tools answers from the recalled memories, with it off or with a token budget too small for one record it does not (real model, 3 small runs and a save)',
    needs: [],
    async run(t, ctx) {
      const target = needModel(t, ctx);
      const template = await createTemplate(ctx, { name: ctx.tmp('mp-inject'), config: { ...EFFECT_CONFIG, finalTopK: 3 } });
      t.must('the template is created', template.status === 201, `HTTP ${template.status} ${clip(messageOf(template), 160)}`);
      const setConfig = async (label, extra) => {
        const response = await ctx.client.put(`/api/admin/memory/policies/${template.json.id}`, { name: template.json.name, config: { ...EFFECT_CONFIG, finalTopK: 3, ...extra } });
        t.must(`the template accepts ${label}`, response.status === 200, `HTTP ${response.status} ${clip(messageOf(response), 160)}`);
      };
      // The writer has the memory tools; the reader has none, so anything it knows comes from the injected block.
      const writer = await ctx.createAgent('mp-inject-writer', { provider: target.provider, model: target.model, body: { toolNames: ['save_memory', 'search_memory'], systemPrompt: 'You are a precise test assistant. Use the memory tools exactly as the user asks, once per request, and answer with one word.' } });
      const reader = await ctx.createAgent('mp-inject-reader', { provider: target.provider, model: target.model, body: { toolNames: [], memoryPolicyId: template.json.id, systemPrompt: 'You answer from the recalled memory records given to you in the conversation, never from anything else. When the user sends a few words, list the label (the word before the colon) of every memory record that contains it. If you were given no memory records, reply with exactly: NO MEMORIES.' } });
      const saved = await saveEffectFacts(t, ctx, writer, new Set());
      t.must(`the model saved at least three of the five facts as memories (${saved.size} saved)`, saved.size >= 3, saved.size);
      const labelsIn = (text) => [...new Set((String(text).toLowerCase().match(/tangerine-[a-e]/g) ?? []))];

      await setConfig('auto-injection on', { autoInjectIntoContext: true });
      const on = await runAgent(t, ctx, reader, EFFECT_WORD);
      t.check('auto-injection on: the agent without memory tools names the labels of recalled memories (the memory block reached the model)', labelsIn(on.text).length >= 1 && !/NO MEMORIES/i.test(on.text), clip(on.text, 300));
      t.check('auto-injection on: it never searched through a tool (it has none)', on.calls.length === 0, on.calls.map((call) => call.name));
      t.metric('injectedLabels', labelsIn(on.text));

      await setConfig('auto-injection on with a token budget of 1', { autoInjectIntoContext: true, autoInjectTokenBudget: 1 });
      const tiny = await runAgent(t, ctx, reader, EFFECT_WORD);
      t.check('auto-injection on with a token budget too small for one record: no block is added, the agent has nothing to name', labelsIn(tiny.text).length === 0, clip(tiny.text, 300));

      await setConfig('auto-injection off', { autoInjectIntoContext: false });
      const off = await runAgent(t, ctx, reader, EFFECT_WORD);
      t.check('auto-injection off: the agent has no memory and names no label', labelsIn(off.text).length === 0, clip(off.text, 300));
    }
  }
];
