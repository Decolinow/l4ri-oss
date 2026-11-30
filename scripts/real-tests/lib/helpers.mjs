// Helpers shared by several scenario files: price overrides, budgets, the usage ledger, the workspace file seed.
import { ECHO_URL, VALUES, isFixtureBudget } from '../fixtures/manifest.mjs';
import { useFixture } from './fixtures.mjs';
import { sleep } from './util.mjs';
import { runAndWait, usageOf } from './runs.mjs';

export const OVERRIDE_NOTE = 'Real-world validation harness override; the harness reverts it. Safe to delete.';

/** The pricing overview row of a model (the provider name the price list uses for it), or null. */
export async function findPriceRow(ctx, model) {
  const overview = (await ctx.client.get('/api/admin/pricing/overview', { expect: 200 })).json;
  const rows = (overview.items ?? []).filter((item) => item.modelId.toLowerCase() === model.toLowerCase());
  return { overview, rows, row: rows.find((item) => item.kind === 'chat') ?? rows[0] ?? null };
}

/**
 * Gives the model a chat price override and registers the revert (it runs even with --keep: overrides are host-wide).
 * Returns { override, providerUsed } or ends the scenario as skipped when the account may not write overrides or an
 * override already exists for the pair (it is never replaced).
 */
export async function setChatPrice(t, ctx, { model = ctx.model, inputPer1M, outputPer1M, verify }) {
  const { client } = ctx;
  const { row } = await findPriceRow(ctx, model);
  const candidates = [...new Set([row?.provider, ctx.provider.name, ctx.provider.displayName, 'unknown'].filter(Boolean))];
  const existing = (await client.get('/api/admin/pricing/overrides', { expect: 200 })).json ?? [];
  for (const candidate of candidates) {
    if (existing.some((item) => item.provider.toLowerCase() === candidate.toLowerCase() && item.modelName.toLowerCase() === model.toLowerCase())) {
      t.skip(`an override for ${candidate}/${model} already exists on this host; the harness never replaces someone's override`);
    }
  }
  const create = (provider) => client.post('/api/admin/pricing/overrides', {
    provider, modelName: model, kind: 'chat', currency: 'USD', note: OVERRIDE_NOTE,
    prices: { per_1m_input_tokens: inputPer1M, per_1m_output_tokens: outputPer1M }
  });
  const attempts = [];
  for (const provider of candidates) {
    const response = await create(provider);
    if (response.status === 403) t.skip("the test account lacks 'lari.tenants.manage' (host pricing manage): price overrides cannot be written");
    if (response.status === 201 || response.status === 200) {
      const override = response.json;
      ctx.defer(`revert price override ${provider}/${model}`, () => client.del(`/api/admin/pricing/overrides/${override.id}`), { always: true, scenario: true });
      // The price list name that a model resolves under is the provider's own: keep the override only when it takes effect.
      if (verify && !(await verify())) {
        await client.del(`/api/admin/pricing/overrides/${override.id}`);
        attempts.push({ provider, id: override.id, effective: false });
        continue;
      }
      return { override, provider, id: override.id, remove: async () => client.del(`/api/admin/pricing/overrides/${override.id}`, { expect: 204 }), candidates };
    }
    attempts.push({ provider, status: response.status, message: response.json?.message });
  }
  throw new Error(`No price override could be created: ${JSON.stringify(attempts)}`);
}

/** Creates a run on an agent and returns { result, usage }. */
export async function runAgent(client, agentName, input, wait) {
  const result = await runAndWait(client, { agent: { name: agentName }, input }, wait);
  return { result, usage: usageOf(result.events) };
}

// ---- budgets -------------------------------------------------------------------------------------------------

export async function createBudget(ctx, body) {
  if (!body.agentId && !body.userId) throw new Error('The harness never creates an unscoped (tenant-wide) budget on a host.');
  const response = await ctx.client.post('/api/admin/budgets', body, { expect: 201 });
  const budget = response.json;
  // Always removed, even with --keep: a kept budget would refuse the next run.
  ctx.defer(`delete budget ${budget.id}`, () => ctx.client.del(`/api/admin/budgets/${budget.id}`), { scenario: true, always: true });
  return budget;
}

/** A budget no one else has: how big a limit has to be to count as "no practical limit" for a token budget. */
export const HUGE_TOKENS = 1_000_000_000;

/**
 * Creates a TENANT-WIDE budget (no agent, no user). It applies to every user and agent of the tenant while it exists, so the
 * scenario that uses it must keep it short and call `dropBudget` in a `finally`. Ends the scenario as skipped when the tenant already
 * has an active tenant-wide budget (the harness never stacks on, or touches, someone's budget). Also registered for the cleanup.
 */
export async function createTenantBudget(t, ctx, body) {
  const existing = (await ctx.client.get('/api/admin/budgets', { expect: 200 })).json ?? [];
  // The demo budgets of the base data (huge limits, never blocking) are ignored: the most restrictive limit wins, and the tiny transient budget is what the scenario asserts on.
  const active = existing.filter((budget) => budget.isActive && !budget.agentId && !budget.userId && !isFixtureBudget(budget));
  if (active.length > 0) t.skip(`the tenant already has an active tenant-wide budget that is not a demo budget (${active.map((budget) => budget.id).join(', ')}); the harness will not run next to it`);
  const response = await ctx.client.post('/api/admin/budgets', { ...body, userId: null, agentId: null }, { expect: 201 });
  const budget = response.json;
  ctx.defer(`delete tenant budget ${budget.id}`, () => dropBudget(ctx, budget.id), { scenario: true, always: true });
  return budget;
}

/** Deletes a budget now (a missing one is fine); safe to call twice. */
export async function dropBudget(ctx, budgetId) {
  const response = await ctx.client.del(`/api/admin/budgets/${budgetId}`);
  if (![200, 204, 404].includes(response.status)) throw new Error(`Deleting budget ${budgetId} answered HTTP ${response.status}`);
}

export async function budgetProgress(ctx, budgetId) {
  const report = (await ctx.client.get('/api/admin/budgets/progress', { expect: 200 })).json;
  return (report.budgets ?? []).find((entry) => entry.budgetId === budgetId) ?? null;
}

/** Waits for the budget progress to count at least `minimum` (the session usage is written in the background). */
export async function waitSpend(ctx, budgetId, minimum, timeoutMs = 15_000) {
  let progress = null;
  await ctx.until(async () => {
    progress = await budgetProgress(ctx, budgetId);
    return progress && progress.currentSpend >= minimum;
  }, { timeoutMs, intervalMs: 800 });
  return progress;
}

/** Tokens (and cost) the usage ledger holds for an agent, from the analytics report. */
export async function ledgerOfAgent(ctx, agentId) {
  const report = (await ctx.client.get('/api/admin/analytics/usage', { expect: 200 })).json;
  const row = (report.byAgent ?? []).find((entry) => entry.agentId === agentId);
  return { tokens: row?.totalTokens ?? 0, cost: row?.totalCost ?? 0, sessions: row?.sessionCount ?? 0 };
}

/**
 * Tokens the usage ledger holds for an agent across ALL its model calls (the per-execution view), including the runs without a
 * session, such as a delegated child run. `ledgerOfAgent` reads the per-session view, which leaves those out.
 */
export async function executionOfAgent(ctx, agentId) {
  const report = (await ctx.client.get('/api/admin/analytics/usage', { expect: 200 })).json;
  const rows = (report.byExecution ?? []).filter((entry) => entry.agentId === agentId);
  return { tokens: rows.reduce((sum, row) => sum + (row.tokens ?? 0), 0), records: rows.reduce((sum, row) => sum + (row.records ?? 0), 0) };
}

/** Waits until the per-execution ledger of the agent stops changing (the usage writes are background work). */
export async function settledExecution(ctx, agentId, { quietMs = 2500, timeoutMs = 20_000 } = {}) {
  let last = await executionOfAgent(ctx, agentId);
  let stableSince = Date.now();
  const started = Date.now();
  while (Date.now() - started < timeoutMs) {
    await sleep(700);
    const now = await executionOfAgent(ctx, agentId);
    if (now.tokens !== last.tokens) {
      last = now;
      stableSince = Date.now();
    } else if (Date.now() - stableSince >= quietMs) break;
  }
  return last;
}

/** Lets the background usage writes settle: returns when the ledger of the agent stops changing. */
export async function settledLedger(ctx, agentId, { quietMs = 2500, timeoutMs = 20_000 } = {}) {
  let last = await ledgerOfAgent(ctx, agentId);
  let stableSince = Date.now();
  const started = Date.now();
  while (Date.now() - started < timeoutMs) {
    await sleep(700);
    const now = await ledgerOfAgent(ctx, agentId);
    if (now.tokens !== last.tokens) {
      last = now;
      stableSince = Date.now();
    } else if (Date.now() - stableSince >= quietMs) break;
  }
  return last;
}

// ---- the echo tools of the base data ---------------------------------------------------------------------------

/**
 * The managed API echo tool of the base data (fixed marker, fixed name): `approval` (Inline, requires approval) or `background`
 * (Background mode, requires approval). Ends the scenario as skipped when the host blocks the outbound call (its egress policy) or the
 * endpoint cannot be reached, and says so; the probe runs once per run. Returns { tool, exposedName, marker }.
 */
export async function useEchoTool(t, ctx, which = 'approval') {
  const tool = await useFixture(t, ctx, which === 'background' ? 'tool:echo-background' : 'tool:echo-approval');
  const marker = which === 'background' ? VALUES.echoBackgroundMarker : VALUES.echoApprovalMarker;
  ctx.echoProbes ??= new Map();
  if (!ctx.echoProbes.has(which)) {
    // Probe the outbound call once: a host egress policy can block it, and then the scenario cannot run.
    const probe = await ctx.client.post(`/api/admin/integrations/api-tools/${tool.id}/test`, { arguments: '{}' });
    ctx.echoProbes.set(which, { status: probe.status, ok: probe.status === 200 && (probe.text ?? '').includes(marker), text: probe.text ?? '' });
  }
  const probe = ctx.echoProbes.get(which);
  if (!probe.ok) {
    ctx.finding(`The managed API tool could not reach the echo endpoint ${ECHO_URL} (HTTP ${probe.status}); approvals and background scenarios were skipped. Set LARI_ECHO_URL to a reachable echo service (then run --seed), or check the host's outbound policy.`);
    t.skip(`the echo endpoint ${ECHO_URL} is not reachable through the host (HTTP ${probe.status}: ${probe.text.slice(0, 160)})`);
  }
  return { tool: tool.raw, exposedName: tool.exposedName, marker };
}

/** The user message that makes a run call the tool: plain words for a model, `tool:<name>` for the offline provider. */
export function callToolPrompt(ctx, exposedName, extra = 'then tell me the marker value from its result') {
  const base = `Call the tool ${exposedName} exactly once, ${extra}.`;
  return ctx.offline ? `${base} tool:${exposedName}` : base;
}
