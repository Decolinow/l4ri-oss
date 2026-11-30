// The shared "lab" of the memory search scenarios: transient users that own a labelled corpus, a transient agent with the two memory tools and
// no search template (so the tenant ranking policy decides), and the helpers that write the corpus, search it and read what the host did.
//
// Memory has no direct write or search route for a person's memories, so a real model saves them with save_memory and searches with
// search_memory (exact arguments in the prompt, one run for several tool calls), the way quality.memory-matrix does. A lane is one user with
// one corpus (a language); the lab keeps the lanes of a run so several scenarios share one written corpus. Everything it creates is removed
// when the run ends: the memories of every user, the agent, the sessions; the accounts are deactivated.
//
// The tenant ranking policy is tenant-wide: a scenario that changes it uses `useTenantRanking`, which stores the policy that was there and puts
// it back when the scenario ends (also with --keep). Use a test host.
import { ApiClient } from './client.mjs';
import { ensureAccount, loginAs, passwordOf } from './accounts.mjs';
import { dedupeRanked, evaluateQuery } from './metrics.mjs';
import { normalizeContent, rankingBodyFromPolicy } from './memory-search-cases.mjs';
import { parseToolJson, strategyOf } from './policy-cases.mjs';
import { startRun, toolCalls, usageOf, waitForRun } from './runs.mjs';
import { clip } from './util.mjs';

const TERMINAL = ['Completed', 'Cancelled', 'Failed'];
const messageOf = (response) => response.json?.message ?? response.text ?? '';

/** The model a scenario that writes and searches memories needs, or the end of the scenario (the offline provider cannot call the tools). */
export function needModel(t, ctx) {
  const reason = ctx.chatUnavailableReason();
  if (reason || ctx.offline) t.requiresRealProvider(reason ?? 'the offline provider cannot call save_memory and search_memory with arguments');
  return { provider: ctx.provider.name, model: ctx.model };
}

const argsOf = (call) => {
  if (call?.args && typeof call.args === 'object') return call.args;
  try {
    return JSON.parse(call?.args ?? '{}');
  } catch {
    return {};
  }
};

// ---- the agent and the lanes ----------------------------------------------------------------------------------------------------

const LAB_PROMPT = 'You are a precise test assistant. Use the memory tools exactly as the user asks, once per listed item, and answer with one word.';

/** The lab of this run: `{ agent, lanes: Map }`, created on first use and kept on the context for the scenarios that follow. */
export async function getLab(t, ctx) {
  if (ctx.memoryLab) return ctx.memoryLab;
  const target = needModel(t, ctx);
  const agent = await ctx.createAgent('ms-lab', { provider: target.provider, model: target.model, body: { toolNames: ['save_memory', 'search_memory'], systemPrompt: LAB_PROMPT } });
  ctx.memoryLab = { agent, target, lanes: new Map() };
  return ctx.memoryLab;
}

/**
 * Opens (or returns) the lane `id`: a transient user with a corpus. `corpus` is { language, gold, queries }; `userName` a stable name
 * `lari-demo-tmp-...`. `scope` is how long the lane lives: `run` (the default: the lane is shared by the scenarios that follow and its cleanup and the
 * deactivation of its account run when the run ends) or `scenario` (a lane of one scenario). `existing` is `{ user, userId }` of an account the caller
 * already signed in and will deactivate itself. The memories of the user are erased first (a leftover of a stopped run; `clear: false` keeps them, for a user whose memories the
 * caller wrote itself) and again at the end of the run.
 */
export async function openLane(t, ctx, { id, userName, corpus, clear = true, scope = 'run', existing = null }) {
  const lab = await getLab(t, ctx);
  if (lab.lanes.has(id)) return lab.lanes.get(id);
  const scenario = scope === 'scenario';
  let user;
  let userId;
  if (existing) {
    // The caller owns the account (and its deactivation): only the memories, sessions and the lane are managed here.
    ({ user, userId } = existing);
  } else {
    // The deactivation is registered first, so it runs last: the cleanups below need the account to sign in.
    const account = await ensureAccount(t, ctx, userName, { profileIds: ['developer'], scenario });
    const signed = await loginAs(ctx, userName);
    t.must(`the transient memory user ${userName} signs in`, signed.status === 200 && Boolean(signed.json?.accessToken), `HTTP ${signed.status}`);
    user = new ApiClient({ url: ctx.client.url, tenant: ctx.client.tenant, user: userName, password: passwordOf(ctx, userName) });
    userId = signed.json.profile?.userId ?? account.userId;
  }
  const erase = () => user.del('/api/lari/memories');
  if (clear) {
    const cleared = await erase();
    t.must(`the memories of ${userName} are cleared`, cleared.status === 200, `HTTP ${cleared.status}`);
  }
  ctx.defer(`erase the memories of ${userName}`, erase, { always: true, scenario });
  const lane = {
    id,
    scope,
    userName,
    user,
    userId,
    language: corpus.language,
    gold: corpus.gold,
    queries: corpus.queries,
    keyOf: new Map(corpus.gold.map((memory) => [normalizeContent(memory.content), memory.key])),
    saved: new Map(),
    agent: lab.agent
  };
  lab.lanes.set(id, lane);
  return lane;
}

/** One run as the lane's user. The session it creates is deleted at the end of the run. */
export async function runAsLane(t, ctx, lane, input, { sessionId, agent = lane.agent } = {}) {
  const started = await startRun(lane.user, { agent: { name: agent.name }, input, sessionId });
  const done = await waitForRun(lane.user, started.runId, { timeoutMs: 300_000 });
  t.addRun({ runId: started.runId }, usageOf(done.events));
  if (started.sessionId) ctx.defer(`delete session ${started.sessionId} of ${lane.userName}`, () => lane.user.del(`/api/lari/sessions/${started.sessionId}`), { always: true, scenario: lane.scope === 'scenario' });
  return { calls: toolCalls(done.events), events: done.events, state: done.state, sessionId: started.sessionId, runId: started.runId };
}

const savePrompt = (items) => `Call save_memory exactly once for each item below, in the order listed, with exactly these arguments (content, reason, category, importance). Do not change the text, do not merge or skip items. Then reply with the single word done.\n${items.map((item, index) => `${index + 1}. ${JSON.stringify({ content: item.content, reason: item.reason, category: item.category, importance: item.importance })}`).join('\n')}`;

/** Saves the items with the model (up to three attempts for what is still missing). `lane.saved` maps key to { id, importance }. */
export async function saveItems(t, ctx, lane, items) {
  for (let attempt = 1; attempt <= 3; attempt++) {
    const missing = items.filter((item) => !lane.saved.has(item.key));
    if (missing.length === 0) return;
    const run = await runAsLane(t, ctx, lane, savePrompt(missing));
    for (const call of run.calls.filter((entry) => entry.name === 'save_memory' && entry.isError === false)) {
      const parsed = parseToolJson(call.result);
      const id = parsed?.memoryId;
      if (!id) continue;
      ctx.defer(`delete memory ${id}`, () => lane.user.del(`/api/lari/memories/${id}`), { always: true, scenario: lane.scope === 'scenario' });
      const key = lane.keyOf.get(normalizeContent(argsOf(call).content));
      if (key && !lane.saved.has(key)) lane.saved.set(key, { id, importance: parsed.Importance ?? parsed.importance });
    }
  }
}

/**
 * Writes the whole corpus of a lane once (a second call writes nothing) and waits until the user lists every memory. Returns
 * { missing, tiersReached, vectorActive }: `vectorActive` is true when every saved memory reached the vector tier.
 */
export async function writeLane(t, ctx, lane, items = lane.gold) {
  await saveItems(t, ctx, lane, items);
  const missing = items.filter((memory) => !lane.saved.has(memory.key)).map((memory) => memory.key);
  let rows = [];
  await ctx.until(async () => {
    rows = (await lane.user.get('/api/lari/memories')).json ?? [];
    return items.every((memory) => !lane.saved.has(memory.key) || rows.some((row) => row.id === lane.saved.get(memory.key).id));
  }, { timeoutMs: 30_000, intervalMs: 1_000 });
  const mine = rows.filter((row) => [...lane.saved.values()].some((entry) => entry.id === row.id));
  const tiersReached = [...new Set(mine.flatMap((row) => (row.tiers ?? []).map(String)))];
  const vectorActive = mine.length > 0 && mine.every((row) => (row.tiers ?? []).map(String).some((tier) => /vector|^1$/i.test(tier)));
  lane.tiersReached = tiersReached;
  lane.vectorActive = vectorActive;
  return { missing, tiersReached, vectorActive, listed: mine.length };
}

// ---- searching ------------------------------------------------------------------------------------------------------------------

/** The memories of a search_memory result as { key, content, relevance, importance, createdAt }, best first. */
export function readSearch(lane, result) {
  const parsed = parseToolJson(result);
  if (!parsed) return null;
  const memories = Array.isArray(parsed.memories) ? parsed.memories : [];
  return {
    found: parsed.found !== false && memories.length > 0,
    config: parsed.config ?? null,
    items: memories.map((memory) => {
      const content = memory.content ?? memory.Content ?? '';
      return { key: lane.keyOf.get(normalizeContent(content)) ?? `unknown:${clip(content, 24)}`, content, relevance: Number(memory.relevance), importance: memory.importance ?? memory.Importance, createdAt: memory.createdAt ?? memory.CreatedAt };
    })
  };
}

const searchPrompt = (queries, limit) => `Call search_memory once for each query below, in order, with the query text exactly as written and limit ${limit}. Make every call, then reply with the single word done.\n${queries.map((query, index) => `${index + 1}. ${JSON.stringify(query)}`).join('\n')}`;

/** Runs the queries as the lane's user and returns Map(text -> [reads]); a text that occurs twice is searched twice; up to two attempts for what is missing. */
export async function searchTexts(t, ctx, lane, texts, { limit = 5 } = {}) {
  const wanted = new Map();
  for (const text of texts) wanted.set(text, (wanted.get(text) ?? 0) + 1);
  const found = new Map();
  for (let attempt = 1; attempt <= 2; attempt++) {
    const todo = [];
    for (const [text, count] of wanted) for (let i = (found.get(text) ?? []).length; i < count; i++) todo.push(text);
    if (todo.length === 0) break;
    const run = await runAsLane(t, ctx, lane, searchPrompt(todo, limit));
    for (const call of run.calls.filter((entry) => entry.name === 'search_memory' && entry.isError === false)) {
      const asked = normalizeContent(argsOf(call).query);
      const text = [...wanted.keys()].find((candidate) => normalizeContent(candidate) === asked);
      const read = readSearch(lane, call.result);
      if (!text || !read || (found.get(text) ?? []).length >= wanted.get(text)) continue;
      found.set(text, [...(found.get(text) ?? []), read]);
    }
  }
  return found;
}

/**
 * Runs the queries of a lane (all of them, or the given ones) and returns the per-query reads with their metrics:
 * `[{ id, kind, query, gold, read, ranked, ...evaluateQuery }]`, or null when the model did not make every call.
 */
export async function runQueries(t, ctx, lane, queries = lane.queries, { limit = 5 } = {}) {
  const found = await searchTexts(t, ctx, lane, queries.map((query) => query.query), { limit });
  if (!queries.every((query) => (found.get(query.query) ?? []).length > 0)) return null;
  return queries.map((query) => {
    const read = found.get(query.query)[0];
    return { ...query, read, ranked: dedupeRanked(read.items.map((item) => item.key)), ...evaluateQuery(read.items.map((item) => item.key), query.gold) };
  });
}

/** The search entries of the user in the memory audit, newest first. */
export async function searchEntries(ctx, lane) {
  const response = await ctx.client.get(`/api/admin/memory-policy/audit?limit=500&userId=${encodeURIComponent(lane.userId)}`);
  const entries = Array.isArray(response.json) ? response.json : [];
  return entries.filter((entry) => /search/i.test(String(entry.action)) || entry.action === 1).sort((a, b) => Date.parse(b.timestamp) - Date.parse(a.timestamp));
}

/** The strategies the host ran for the `count` newest searches of the lane (the `resolvedStrategy` of the audit entries), newest first. */
export async function ranStrategies(ctx, lane, count = 1) {
  return (await searchEntries(ctx, lane)).slice(0, count).map(strategyOf);
}

// ---- the tenant ranking policy --------------------------------------------------------------------------------------------------

/**
 * Stores the tenant ranking policy that is there now and registers its restore for the end of the scenario (also with --keep). Returns the
 * policy as read. Call once per scenario, before the first change.
 */
export async function useTenantRanking(t, ctx) {
  const read = await ctx.client.get('/api/admin/memory/ranking-policy');
  t.must('the tenant ranking policy is readable', read.status === 200, `HTTP ${read.status} ${clip(messageOf(read), 160)}`);
  const restoreBody = rankingBodyFromPolicy(read.json);
  ctx.defer('restore the tenant memory ranking policy', () => ctx.client.put('/api/admin/memory/ranking-policy', restoreBody), { always: true, scenario: true });
  return read.json;
}

/** PUTs a tenant ranking body and returns the response (the caller checks the status). */
export const putTenantRanking = (ctx, body) => ctx.client.put('/api/admin/memory/ranking-policy', body);

/** Reads the tenant ranking policy. */
export const getTenantRanking = (ctx) => ctx.client.get('/api/admin/memory/ranking-policy');

/** The host's graph memory status (`recallEnabled`), or null when the route is not available to this account. */
export async function graphStatus(ctx) {
  const response = await ctx.client.get('/api/admin/memory/graph/status');
  return response.status === 200 ? response.json : null;
}

// ---- the embedding ---------------------------------------------------------------------------------------------------------------

/** The embedding status of the tenant (`GET /api/admin/memory/embedding/status`), or null when the host has no memory embedding administration. */
export async function embeddingStatus(ctx) {
  const response = await ctx.client.get('/api/admin/memory/embedding/status');
  return response.status === 200 ? response.json : null;
}

/** Polls the embedding status until the run `runId` is over (a terminal state) or the time is up. Returns the last status read (null when none could be read). */
export async function waitForReindex(ctx, runId, { timeoutMs, intervalMs = 2_000 } = {}) {
  let last = null;
  await ctx.until(async () => {
    last = await embeddingStatus(ctx);
    return Boolean(last?.run) && last.run.id === runId && TERMINAL.includes(String(last.run.state));
  }, { timeoutMs, intervalMs });
  return last;
}
