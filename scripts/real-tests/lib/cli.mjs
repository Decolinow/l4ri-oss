// Helpers of the `cli` suite (Claude Code CLI agents). The functions that read data are pure (no host, no network) so that
// scripts/tests/real-tests-cli.test.mjs can pin them; the ones that talk to the host take the harness client.
//
// The suite never contains a credential: the provider key of the CLI profile is host configuration (Runtime__CliAgents__*), the harness
// only discovers the profile through GET /api/admin/agent-execution-options, which lists ids and models and no key.
import { findPriceRow } from './helpers.mjs';
import { TERMINAL, camelKeys, pick } from './runs.mjs';
import { sleep } from './util.mjs';

export const CLI_KIND = 'claude-code';
/** The cheapest chat model of the Anthropic catalogue; a suite run never uses a dearer one (see pickRoute). */
export const DEFAULT_HAIKU = 'claude-haiku-5-5';

/** Every event type the host can publish (AgentRunEventType): an unknown name in a run is a protocol drift. */
export const KNOWN_EVENT_TYPES = new Set([
  'RunCreated', 'RunStarted', 'AgentStarted', 'ContextAssemblyStarted', 'RetrievalCompleted', 'ModelRequestStarted', 'OutputDeltaProduced',
  'ReasoningDeltaProduced', 'ToolCallRequested', 'ApprovalRequested', 'ToolCallStarted', 'ToolCallProgressed', 'ToolCallCompleted',
  'DelegationStarted', 'DelegationCompleted', 'UsageRecorded', 'ArtifactProduced', 'RunCompleted', 'RunFailed', 'RunCancelled',
  'ToolAuthorizationDenied', 'BudgetExceeded', 'BudgetAlert', 'ContextCompacted', 'ContextLimitExceeded', 'SkillActivated',
  'SkillSearchPerformed', 'DomainStageCompleted', 'CitationsRecorded', 'AttachmentsStaged', 'BackgroundActionRequested',
  'BackgroundActionApproved', 'BackgroundActionRejected', 'BackgroundActionStarted', 'BackgroundActionSucceeded', 'BackgroundActionFailed',
  'BackgroundActionCancelled', 'BackgroundActionExpired', 'HookStarted', 'HookCompleted', 'HookFailed', 'ApprovalDecided'
]);

/** The event types a plain answer has on every executor: the shape a CLI run must share with a native run of the same prompt. */
export const CORE_ANSWER_TYPES = ['RunStarted', 'OutputDeltaProduced', 'UsageRecorded', 'RunCompleted'];

// ---- route discovery ----------------------------------------------------------------------------------------------------------

/**
 * Picks the Claude Code route from the body of GET /api/admin/agent-execution-options: { profileId, connectionId, provider, modelId } or
 * { reason }. The model must be a Haiku one (cost guard): `wanted` (LARI_CLI_MODEL) when it is listed, else DEFAULT_HAIKU, else the
 * first listed Haiku model. A profile that offers no Haiku model is not used, however configured.
 */
export function pickRoute(options, { wanted } = {}) {
  const profiles = (Array.isArray(options) ? options : []).filter((profile) => profile?.executionKind === CLI_KIND);
  if (profiles.length === 0) return { reason: `no ${CLI_KIND} execution profile is enabled for this tenant (Runtime:CliAgents is off, the profile belongs to another tenant, or the API container has no claude CLI: see docs/runtime/cli-agents.md and \`scripts/local-stack.sh update --cli-agents\`)` };
  const offered = [];
  for (const profile of profiles) {
    for (const connection of profile.connections ?? []) {
      for (const model of connection.models ?? []) offered.push({ profileId: profile.profileId, connectionId: connection.id, provider: connection.provider, modelId: typeof model === 'string' ? model : model.id });
    }
  }
  const haiku = offered.filter((entry) => /haiku/i.test(entry.modelId));
  if (haiku.length === 0) return { reason: `the ${CLI_KIND} profile offers no Haiku model (${offered.map((entry) => entry.modelId).join(', ') || 'no model'}); the suite never spends on a dearer model: allow ${DEFAULT_HAIKU} on the connection (LARI_CLAUDE_MODEL)` };
  const pinned = wanted ? haiku.find((entry) => entry.modelId === wanted) : null;
  if (wanted && !pinned) return { reason: `LARI_CLI_MODEL=${wanted} is not a Haiku model offered by the profile (${haiku.map((entry) => entry.modelId).join(', ')})` };
  return pinned ?? haiku.find((entry) => entry.modelId === DEFAULT_HAIKU) ?? haiku[0];
}

/**
 * The skip reason when the key of the CLI connection is the Anthropic provider module's (the local stack default, `provider:anthropic`) and the module
 * has no ApiKey: `providers` is the harness list of model providers ({ name, missing }). Null when the module has a key, is not listed, or the operator
 * says the connection carries its own key (`LARI_CLI_ENV_KEY=1`, a key of the API container's environment).
 */
export function providerKeyReason(providers, env = process.env) {
  if (env.LARI_CLI_ENV_KEY === '1') return null;
  const anthropic = (providers ?? []).find((provider) => provider?.name === 'anthropic');
  if (!anthropic || !(anthropic.missing ?? []).includes('ApiKey')) return null;
  return 'the Anthropic provider module has no ApiKey (Admin > Modules > Anthropic > API Key, for this tenant): the Claude Code connection reads its key from that module (provider:anthropic); set it, or set LARI_CLI_ENV_KEY=1 when the API container carries its own key';
}

/** True when the events of a failed run say the provider module has no key (the host refuses the attempt before a process starts). */
export function providerKeyFailure(events) {
  return /provider module has no ApiKey configured/i.test(JSON.stringify(events ?? []));
}

/** The agent body of a Claude Code agent (the CLI fields replace chatClientName; a native field would be refused). */
export function cliAgentBody(route, name, overrides = {}) {
  return {
    name,
    description: 'Real-world validation CLI agent (Claude Code, Haiku). Transient: the harness deletes it.',
    systemPrompt: 'You are a precise test assistant. Follow the instructions of the user exactly and answer in as few words as possible.',
    executionKind: CLI_KIND,
    executionProfileId: route.profileId,
    providerConnectionId: route.connectionId,
    modelId: route.modelId,
    isEnabled: true,
    toolNames: [],
    knowledgeBases: [],
    tags: ['lari-demo-tmp'],
    ...overrides
  };
}

// ---- usage and cost ----------------------------------------------------------------------------------------------------------

/** Sums the UsageRecorded events (cache tokens included, which dominate a Claude Code turn): { input, output, cacheRead, cacheWrite, cost, records, unpriced }. */
export function usageDetail(events) {
  const sum = { input: 0, output: 0, cacheRead: 0, cacheWrite: 0, cost: 0, records: 0, unpriced: 0 };
  for (const event of events) {
    if (event.type !== 'UsageRecorded') continue;
    const tokens = camelKeys(pick(event.data, 'tokens') ?? {});
    sum.records++;
    sum.input += tokens.inputTokens ?? 0;
    sum.output += tokens.outputTokens ?? 0;
    sum.cacheRead += tokens.cacheReadTokens ?? 0;
    sum.cacheWrite += tokens.cacheWriteTokens ?? 0;
    const cost = pick(event.data, 'estimatedCost');
    if (cost == null) sum.unpriced++;
    else sum.cost += Number(cost);
  }
  return sum;
}

/**
 * The cost the catalogue price gives for the tokens: input, output, cache read and cache write each at their own rate (the Anthropic
 * `input_tokens` already excludes the cache parts). `prices` is the `effective.prices` of a pricing overview row (per_1m_* keys).
 * Returns null when a rate that is needed is missing. The one-hour cache write class and the long-prompt tier are not modelled: the suite's
 * prompts are tiny and the CLI writes the five-minute class.
 */
export function expectedCost(tokens, prices) {
  if (!prices) return null;
  const parts = [[tokens.input, prices.per_1m_input_tokens], [tokens.output, prices.per_1m_output_tokens], [tokens.cacheRead, prices.per_1m_cache_read_tokens], [tokens.cacheWrite, prices.per_1m_cache_write_tokens]];
  let total = 0;
  for (const [count, price] of parts) {
    if (!count) continue;
    if (typeof price !== 'number') return null;
    total += (count * price) / 1e6;
  }
  return total;
}

export const nearly = (actual, expected, tolerance = 0.02) => Math.abs(actual - expected) <= Math.abs(expected) * tolerance + 1e-9;

// ---- event shape ----------------------------------------------------------------------------------------------------------

export const typeSet = (events) => new Set(events.map((event) => event.type));

/**
 * The ordering and consistency invariants every run must satisfy, native or CLI. Returns the list of violations (empty when it holds):
 * sequences strictly increase; RunStarted is first; exactly one terminal event and it is last; every type is a known one; output deltas
 * and usage lie between the start and the terminal event; a tool call is requested before it completes; a completed run's RunCompleted output
 * equals the streamed deltas.
 */
export function shapeProblems(events, { outputOf, requireStart = true } = {}) {
  const problems = [];
  if (events.length === 0) return ['no events'];
  for (let i = 1; i < events.length; i++) if (!(events[i].sequence > events[i - 1].sequence)) problems.push(`sequence not increasing at ${i} (${events[i - 1].sequence} then ${events[i].sequence})`);
  if (requireStart && events[0].type !== 'RunStarted') problems.push(`the first event is ${events[0].type}, not RunStarted`);
  const unknown = [...typeSet(events)].filter((type) => !KNOWN_EVENT_TYPES.has(type));
  if (unknown.length > 0) problems.push(`unknown event types: ${unknown.join(', ')}`);
  const terminals = events.filter((event) => TERMINAL.has(event.type));
  if (terminals.length !== 1) problems.push(`${terminals.length} terminal events (${terminals.map((event) => event.type).join(', ')})`);
  else if (events.at(-1) !== terminals[0]) problems.push(`the terminal event ${terminals[0].type} is not the last (${events.at(-1).type} follows)`);
  const terminalAt = events.indexOf(terminals[0]);
  events.forEach((event, index) => {
    if (['OutputDeltaProduced', 'UsageRecorded'].includes(event.type) && (index === 0 || (terminalAt >= 0 && index > terminalAt))) problems.push(`${event.type} at ${index} is outside the run (terminal at ${terminalAt})`);
  });
  const requested = new Set();
  let anyRequested = false;
  for (const event of events) {
    // A native run publishes one ToolCallRequested for a whole round (no call id); a CLI run publishes one per call and, in current builds, with the call id.
    // A Completed needs a Requested before it, and the same id when the Requested events carry ids.
    if (event.type === 'ToolCallRequested') { anyRequested = true; if (event.data?.toolCallId) requested.add(event.data.toolCallId); }
    const id = event.data?.toolCallId;
    if (event.type === 'ToolCallCompleted' && id && !anyRequested) problems.push(`ToolCallCompleted ${id} without a ToolCallRequested before it`);
    else if (event.type === 'ToolCallCompleted' && id && requested.size > 0 && !requested.has(id)) problems.push(`ToolCallCompleted ${id} without a ToolCallRequested of the same call before it`);
  }
  if (terminals[0]?.type === 'RunCompleted' && outputOf !== undefined) {
    const finalOutput = terminals[0].data?.output;
    if (typeof finalOutput === 'string' && finalOutput !== outputOf) problems.push('RunCompleted.data.output differs from the streamed deltas');
  }
  return problems;
}

/** The difference between the event types of a CLI run and of a native run of the same prompt, as two sorted lists. */
export function shapeDifference(cliEvents, nativeEvents) {
  const cli = typeSet(cliEvents);
  const native = typeSet(nativeEvents);
  return { cliOnly: [...cli].filter((type) => !native.has(type)).sort(), nativeOnly: [...native].filter((type) => !cli.has(type)).sort() };
}

// ---- leaks ----------------------------------------------------------------------------------------------------------

const LEAK_PATTERNS = [
  [/sk-ant-[A-Za-z0-9_-]{6,}/, 'an Anthropic key'],
  [/\bsk-[A-Za-z0-9_-]{20,}/, 'an API key'],
  [/ANTHROPIC_(?:API_KEY|AUTH_TOKEN)/, 'the key variable name'],
  [/LARI_BRIDGE_TOKEN/, 'the bridge token variable name'],
  [/x-api-key/i, 'the provider key header'],
  [/Bearer\s+[A-Za-z0-9._~+/=-]{16,}/, 'a bearer token']
];

/** What in the text looks like a secret (never the secret itself): a list of descriptions, empty when clean. */
export function secretLeaks(text) {
  const value = typeof text === 'string' ? text : JSON.stringify(text ?? '');
  return LEAK_PATTERNS.filter(([pattern]) => pattern.test(value)).map(([, label]) => label);
}

/**
 * Raw CLI stream text in what the user sees: a line that is a JSON object of the stream-json protocol (`{"type":...`), or a leftover key
 * of it. A model answer may contain braces, so only the protocol's own markers count.
 */
export function rawStreamLeak(text) {
  const value = String(text ?? '');
  const lines = value.split(/\r?\n/).map((line) => line.trim());
  if (lines.some((line) => /^\{\s*"type"\s*:\s*"(?:system|assistant|user|result|stream_event|rate_limit_event)"/.test(line))) return 'a stream-json line';
  if (/"session_id"\s*:|"parent_tool_use_id"\s*:|"stream_event"|"content_block_delta"|"input_json_delta"|"text_delta"/.test(value)) return 'a stream-json field';
  return null;
}

/** The text of a run's root output deltas joined. */
export const answerOf = (events, runId) => events
  .filter((event) => event.type === 'OutputDeltaProduced' && (!event.sourceRunId || event.sourceRunId === (runId ?? event.runId)))
  .map((event) => (typeof event.data === 'string' ? event.data : (event.message ?? '')))
  .join('');

// ---- host calls (not pure: they take the harness client or context) -------------------------------------------------------------


/** True when the operator says the profile enables Workspace and Attachments (LARI_CLI_WORKSPACE=1); the host does not list that flag. */
export const workspaceEnabled = () => process.env.LARI_CLI_WORKSPACE === '1';

/** The Claude Code route of the host, or ends the scenario as skipped with the reason. Memoized per run. */
export async function cliRoute(t, ctx) {
  if (!ctx.cliRoute) {
    const response = await ctx.client.get('/api/admin/agent-execution-options');
    ctx.cliRoute = response.status === 200 ? pickRoute(response.json, { wanted: process.env.LARI_CLI_MODEL }) : { reason: `GET /api/admin/agent-execution-options answered HTTP ${response.status}` };
    ctx.cliOptionsBody = response.text ?? '';
  }
  if (ctx.cliRoute.reason) t.skip(ctx.cliRoute.reason);
  const keyReason = ctx.cliRoute.provider === 'anthropic' ? providerKeyReason(ctx.providers) : null;
  if (keyReason) t.skip(keyReason);
  return ctx.cliRoute;
}

/** Creates a transient Claude Code agent `lari-demo-tmp-cli-<suffix>` (a leftover of a stopped run is removed first) and registers its deletion. */
export async function createCliAgent(ctx, route, suffix, overrides = {}) {
  const { client } = ctx;
  const name = ctx.tmp(`cli-${suffix}`);
  const budgets = (await client.get('/api/admin/budgets')).json ?? [];
  for (const leftover of ((await client.get('/api/admin/agents')).json ?? []).filter((agent) => agent.name === name)) {
    for (const budget of budgets.filter((entry) => entry.agentId === leftover.id)) await client.del(`/api/admin/budgets/${budget.id}`);
    await client.del(`/api/admin/agents/${leftover.id}`);
  }
  const response = await client.post('/api/admin/agents', cliAgentBody(route, name, overrides), { expect: [200, 201] });
  const agent = response.json;
  ctx.defer(`delete CLI agent ${name}`, () => client.del(`/api/admin/agents/${agent.id}`));
  return agent;
}

/** Follows the events of a run until `until(events)` holds, the run ends, or the time is up. Returns { events, matched, ended }. */
export async function pollEvents(client, runId, until, { timeoutMs = 120_000, intervalMs = 400 } = {}) {
  const started = Date.now();
  const events = [];
  let after = 0;
  while (Date.now() - started < timeoutMs) {
    const response = await client.get(`/api/lari/runs/${runId}/events?afterSequence=${after}`);
    if (response.ok && Array.isArray(response.json)) {
      for (const event of response.json) {
        if (event.data && typeof event.data === 'object') event.data = camelKeys(event.data);
        events.push(event);
        after = Math.max(after, event.sequence ?? after);
      }
    }
    const ended = events.some((event) => TERMINAL.has(event.type));
    if (until(events)) return { events, matched: true, ended };
    if (ended) return { events, matched: false, ended };
    await sleep(intervalMs);
  }
  return { events, matched: false, ended: false };
}

/** The effective catalogue price of the chat model on the provider of the route: `effective.prices` (per_1m_* keys) or null. */
export async function catalogPrices(ctx, route) {
  const { rows } = await findPriceRow(ctx, route.modelId);
  const row = rows.find((item) => item.kind === 'chat' && String(item.provider).toLowerCase() === String(route.provider).toLowerCase()) ?? rows.find((item) => String(item.provider).toLowerCase() === String(route.provider).toLowerCase()) ?? null;
  return { row, prices: row?.effective?.prices ?? null, source: row?.effective?.source ?? null };
}

/** The per-execution ledger rows of an agent (executor, provider, model, records, tokens, cost): polled until `minRecords` rows exist or the time is up. */
export async function ledgerRows(ctx, agentId, { minRecords = 1, timeoutMs = 20_000 } = {}) {
  const read = async () => {
    const report = (await ctx.client.get('/api/admin/analytics/usage', { expect: 200 })).json;
    const rows = (report.byExecution ?? []).filter((entry) => entry.agentId === agentId);
    return { rows, records: rows.reduce((sum, row) => sum + (row.records ?? 0), 0), cost: rows.reduce((sum, row) => sum + (row.cost ?? 0), 0), unpriced: rows.reduce((sum, row) => sum + (row.unpricedRecords ?? 0), 0) };
  };
  return (await ctx.until(async () => { const now = await read(); return now.records >= minRecords ? now : null; }, { timeoutMs })) ?? (await read());
}
