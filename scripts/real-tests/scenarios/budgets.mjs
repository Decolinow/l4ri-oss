// Budgets: a token budget and a cost budget on dedicated agents are run to their limit; the refusal, the terminal state,
// the ledger, the progress figures, scope isolation and raising the limit are checked through the API.
// Manual UI checklist (the Budgets admin screen reads the fields asserted here): see docs/operations/real-world-validation.md.
// A budget counts everything its agent spent in the period, so the scenarios that run an agent to its limit need an agent with an
// empty ledger: they use TRANSIENT agents with stable names (lari-demo-tmp-budget-...) that are deleted at the end (and swept at the
// start of a run after a stopped one), and transient budgets that are always removed (a kept budget would refuse the next run). The
// base-data agents never carry a budget.
import { ApiClient } from '../lib/client.mjs';
import { HUGE_TOKENS, createTenantBudget, dropBudget, ledgerOfAgent, settledExecution, budgetProgress, createBudget, runAgent, setChatPrice, settledLedger, waitSpend } from '../lib/helpers.mjs';
import { createCollection, pickEmbeddingProvider, probeEmbedding, uploadDocument, waitIndexed } from '../lib/rag.mjs';
import { eventsOfType, outputText, startRun, usageOf, waitForRun } from '../lib/runs.mjs';
import { VALUES } from '../fixtures/manifest.mjs';
import { clip, sleep } from '../lib/util.mjs';

export const suite = 'budgets';

const PROMPT = 'Reply with exactly the word OK.';
const SYSTEM = 'You are a test assistant. Reply with exactly the word the user asks for and nothing else.';

async function budgetAgent(t, ctx, suffix) {
  return ctx.createAgent(suffix, { body: { systemPrompt: SYSTEM } });
}

function needChat(t, ctx) {
  const reason = ctx.chatUnavailableReason();
  if (reason) t.requiresRealProvider(reason);
}

/** Runs the agent until a run is refused for its budget. Returns { runs, refused, alertSeen, completed }. */
async function runUntilRefused(t, ctx, agent, budget, startSpend, maxRuns = 8) {
  const runs = [];
  let expected = startSpend;
  let alertSeen = false;
  for (let i = 0; i < maxRuns; i++) {
    // The session usage that budgets read is written in the background: let it land before the next admission check.
    if (expected > 0) await waitSpend(ctx, budget.id, Math.floor(expected * 0.99) || 1);
    const { result, usage } = await runAgent(ctx.client, agent.name, PROMPT);
    t.addRun(result, usage);
    alertSeen ||= eventsOfType(result.events, 'BudgetAlert').length > 0;
    runs.push({ state: result.state, usage, events: result.events, terminal: result.terminal, runId: result.runId });
    if (result.state === 'BudgetExceeded') return { runs, refused: runs.at(-1), alertSeen };
    if (result.state !== 'Completed') throw new Error(`Run ${result.runId} ended ${result.state}: ${result.terminal?.message ?? 'no terminal event'}`);
    expected += usage.total;
  }
  return { runs, refused: null, alertSeen };
}

/** The checks every refused run must satisfy. */
async function checkRefusal(t, ctx, agent, budget, refused, label, limitText) {
  const terminal = refused.terminal;
  t.check(`${label}: the run ends with BudgetExceeded`, terminal?.type === 'BudgetExceeded', terminal?.type);
  t.check(`${label}: the message is clear (names the budget, limit and usage)`, /budget/i.test(terminal?.message ?? '') && /exceeded/i.test(terminal?.message ?? '') && /limit/i.test(terminal?.message ?? '') && (limitText ? terminal.message.includes(limitText) : true), terminal?.message);
  const types = refused.events.map((event) => event.type);
  t.check(`${label}: no model call was made (no ModelRequestStarted, output or usage event)`, !types.some((type) => ['ModelRequestStarted', 'OutputDeltaProduced', 'UsageRecorded'].includes(type)), types.join(','));
  const list = (await ctx.client.get('/api/lari/runs?limit=20', { expect: 200 })).json;
  const row = (list.items ?? []).find((item) => item.runId === refused.runId);
  t.check(`${label}: the run list shows the terminal state Failed`, row?.state === 'Failed', row?.state);
  const progress = await budgetProgress(ctx, budget.id);
  // Admission also refuses a run whose estimated size would cross the limit, so the refusal can come below 100% of the limit.
  t.check(`${label}: progress shows the budget used up or approaching (alert flag or breached)`, progress && (progress.isBreached || progress.isApproaching) && progress.usagePercentage > 0.3, progress);
  t.metric(`${label}.progress`, { breached: progress?.isBreached, approaching: progress?.isApproaching, usagePercentage: progress?.usagePercentage });
  // A refusal below 100% comes from the pre-flight check (used + estimated size of the call > limit): the message states the numbers
  // and the progress reports that the next call is blocked, so the screen never looks healthy while the agent is refused.
  if (progress && !progress.isBreached && budget.limitType === 'Tokens') {
    t.check(`${label}: the pre-flight refusal message states used, limit, estimated call size and remaining`, /Used: \d/.test(terminal?.message ?? '') && /Limit: \d/.test(terminal?.message ?? '') && /Estimated call size: \d/.test(terminal?.message ?? '') && /Remaining: \d/.test(terminal?.message ?? ''), terminal?.message);
    // The estimate comes from the agent definitions in the scope of the budget. An agent-scoped budget is judged against its one agent, so the
    // smallest estimate is that agent's and wouldBlockNextCall is set. A tenant- or user-scoped budget is judged against every enabled agent: the flag
    // means "nothing can run" (the smallest estimate does not fit), and a larger agent (the refused one) shows in agentsBlockedCount instead.
    const reason = /Next call blocked: even the smallest agent in scope needs an estimated [\d,]+ tokens > remaining [\d,]+/;
    if (budget.agentId) {
      t.check(`${label}: progress says the next call is blocked (wouldBlockNextCall, estimate and reason) although the budget is not breached`, progress.wouldBlockNextCall === true && progress.estimatedNextCallTokens > 0 && reason.test(progress.blockingReason ?? ''), progress);
    } else {
      const flagged = progress.wouldBlockNextCall === true && reason.test(progress.blockingReason ?? '');
      const partial = progress.wouldBlockNextCall === false && progress.agentsBlockedCount >= 1 && progress.agentsInScope >= progress.agentsBlockedCount && progress.largestAgentEstimateTokens >= progress.estimatedNextCallTokens;
      t.check(`${label}: progress shows the block although the budget is not breached (wouldBlockNextCall with reason, or agentsBlockedCount of agentsInScope agents)`, progress.estimatedNextCallTokens > 0 && (flagged || partial), progress);
    }
  } else if (progress?.isBreached) {
    t.check(`${label}: a used-up budget reports wouldBlockNextCall with a reason`, progress.wouldBlockNextCall === true && Boolean(progress.blockingReason), progress);
  }
  return progress;
}

export const scenarios = [
  {
    id: 'budgets.token-limit',
    title: 'Token budget on a dedicated agent: run to the limit, refusal, no further model calls, raise the limit',
    async run(t, ctx) {
      needChat(t, ctx);
      const agent = await budgetAgent(t, ctx, 'budget-tokens');
      const other = await budgetAgent(t, ctx, 'budget-tokens-other');
      t.addEvidence('agentId', agent.id);

      // Calibrate: one run of the same prompt shows what a run costs in tokens on this model.
      const calibration = await runAgent(ctx.client, agent.name, PROMPT);
      t.addRun(calibration.result, calibration.usage);
      t.must('the calibration run completed with token usage', calibration.result.state === 'Completed' && calibration.usage.total > 0, calibration.result.terminal?.message ?? calibration.usage);
      const perRun = calibration.usage.total;
      // About 2.5 runs fit: the third run starts below the limit and crosses it, the fourth is refused.
      const limit = Math.max(Math.ceil(perRun * 2.5), perRun + 2);
      t.metric('tokensPerRun', perRun);
      t.metric('tokenLimit', limit);

      const budget = await createBudget(ctx, {
        userId: null, agentId: agent.id, limitType: 'Tokens', limit, maxTokensTotal: limit, period: 'Daily', alertThreshold: 0.3, isActive: true, currency: 'USD'
      });
      t.addEvidence('budgetId', budget.id);
      t.check('the budget is stored as a token budget of the agent', budget.agentId === agent.id && budget.limitType === 'Tokens' && budget.effectiveTotalLimit === limit, budget);

      const { runs, refused, alertSeen } = await runUntilRefused(t, ctx, agent, budget, perRun);
      t.must('a run was refused for the budget within 8 runs', refused, runs.map((run) => run.state).join(','));
      t.metric('runsUntilRefused', runs.length);
      // A first budgeted run that is already refused (a large estimate on a real model) has no run in which the alert could show.
      if (runs.length > 1) t.check('the budget alert event (BudgetAlert) was emitted before the limit was reached', alertSeen, 'no BudgetAlert event seen with the alert threshold at 30%');
      else t.skipCheck('the budget alert event was emitted before the limit', 'the first run under the budget was already refused (estimate above the limit)');
      t.addEvidence('refusedRunId', refused.runId);

      await settledLedger(ctx, agent.id);
      const before = await ledgerOfAgent(ctx, agent.id);
      const progress = await checkRefusal(t, ctx, agent, budget, refused, 'first refusal', String(limit));
      t.metric('progressAtRefusal', progress);
      // Two more attempts: still refused and the ledger of the agent does not grow.
      for (let i = 0; i < 2; i++) {
        const again = await runAgent(ctx.client, agent.name, PROMPT);
        t.addRun(again.result, again.usage);
        t.check(`attempt ${i + 2} after the limit is refused`, again.result.state === 'BudgetExceeded', again.result.state);
        t.check(`attempt ${i + 2} records no usage`, again.usage.records === 0, again.usage);
      }
      const after = await settledLedger(ctx, agent.id);
      t.check('the usage ledger of the agent stops growing once the budget is exceeded', after.tokens === before.tokens, `${before.tokens} -> ${after.tokens}`);
      t.metric('ledgerTokens', after.tokens);

      // Scope: another agent of the same tenant is not affected.
      const otherRun = await runAgent(ctx.client, other.name, PROMPT);
      t.addRun(otherRun.result, otherRun.usage);
      t.check('scope isolation: another agent without a budget still runs', otherRun.result.state === 'Completed', otherRun.result.terminal?.message);

      // The user-level status endpoint keeps its fields; without an agent id it reads the tenant and user budgets only, with ?agentId= it includes that agent's budgets.
      const status = (await ctx.client.get('/api/lari/budgets/status', { expect: 200 })).json;
      t.check('GET /api/lari/budgets/status carries budget, currentUsage, isExceeded, usagePercentage', status && 'budget' in status && 'currentUsage' in status && 'isExceeded' in status && 'usagePercentage' in status, status);
      t.check('without an agent id the status does not report the agent budget', status?.budget?.id !== budget.id, status?.budget);
      const agentStatus = (await ctx.client.get(`/api/lari/budgets/status?agentId=${agent.id}`, { expect: 200 })).json;
      t.check('GET /api/lari/budgets/status?agentId= reports the budget of that agent', agentStatus?.budget?.id === budget.id && agentStatus.budget.agentId === agent.id, agentStatus?.budget);
      const badAgent = await ctx.client.get('/api/lari/budgets/status?agentId=not-a-guid');
      t.check('an agentId that is not a GUID is refused with 400', badAgent.status === 400, `HTTP ${badAgent.status}`);

      // Raising the limit lets the agent run again.
      const raised = await ctx.client.put(`/api/admin/budgets/${budget.id}`, { ...budget, limit: limit * 50, maxTokensTotal: limit * 50 }, { expect: 200 });
      t.check('the limit was raised', raised.json?.effectiveTotalLimit === limit * 50, raised.json);
      const resumed = await runAgent(ctx.client, agent.name, PROMPT);
      t.addRun(resumed.result, resumed.usage);
      t.check('after raising the limit the agent runs again', resumed.result.state === 'Completed', resumed.result.terminal?.message);
      const finalProgress = await waitSpend(ctx, budget.id, perRun);
      t.check('progress is below 100% again and not breached', finalProgress && !finalProgress.isBreached && finalProgress.usagePercentage < 1, finalProgress);
      t.check("the progress row of the agent budget has scope 'Agent' and the agent id as scope target", finalProgress?.scope === 'Agent' && finalProgress.scopeTarget === agent.id && finalProgress.agentId === agent.id, finalProgress);
      t.check('after raising the limit the next call is no longer reported as blocked', finalProgress?.wouldBlockNextCall === false && finalProgress.blockingReason == null, finalProgress);
    }
  },
  {
    id: 'budgets.cost-limit',
    title: 'Cost budget on a priced model: run to the limit, refusal, no further model calls',
    async run(t, ctx) {
      needChat(t, ctx);
      const agent = await budgetAgent(t, ctx, 'budget-cost');
      t.addEvidence('agentId', agent.id);
      let calibration = await runAgent(ctx.client, agent.name, PROMPT);
      t.addRun(calibration.result, calibration.usage);
      t.must('the calibration run completed', calibration.result.state === 'Completed', calibration.result.terminal?.message);
      if (calibration.usage.priced === 0) {
        if (!ctx.offline) t.skip(`the model '${ctx.model}' is unpriced on this host: a cost budget cannot count it (see budgets.unpriced-model); add a price override and run again`);
        // Offline dry run: give the offline model a price so the cost path can be exercised.
        const price = await setChatPrice(t, ctx, {
          inputPer1M: 1000,
          outputPer1M: 2000,
          verify: async () => {
            calibration = await runAgent(ctx.client, agent.name, PROMPT);
            t.addRun(calibration.result, calibration.usage);
            return calibration.usage.priced > 0;
          }
        });
        t.note(`Dry run: the local-echo model was priced through an override (price list name '${price.provider}').`);
        if (price.provider === 'unknown') ctx.finding(`A price override for the offline provider resolves only with the provider name 'unknown' (the client reports no provider name); the names ${price.candidates.join(', ')} were tried in this order.`);
        t.must('the priced calibration run produced a cost', calibration.usage.priced > 0 && calibration.usage.cost > 0, calibration.usage);
      }
      const perRun = calibration.usage.cost;
      // The documented example is USD 0.01; a cheap model needs hundreds of runs to reach it, so the limit follows the measured cost.
      const limit = Number((perRun * 2.5).toFixed(8));
      t.metric('costPerRunUsd', perRun);
      t.metric('costLimitUsd', limit);
      const budget = await createBudget(ctx, {
        userId: null, agentId: agent.id, limitType: 'Currency', limit, period: 'Daily', alertThreshold: 0.3, isActive: true, currency: 'USD'
      });
      t.addEvidence('budgetId', budget.id);
      const { runs, refused, alertSeen } = await runUntilRefusedCost(t, ctx, agent, budget, perRun);
      t.must('a run was refused for the cost budget within 8 runs', refused, runs.map((run) => run.state).join(','));
      if (runs.length > 1) t.check('the budget alert event was emitted before the limit was reached', alertSeen, 'no BudgetAlert event');
      else t.skipCheck('the budget alert event was emitted before the limit', 'the first run under the budget was already refused (estimate above the limit)');
      await settledLedger(ctx, agent.id);
      const before = await ledgerOfAgent(ctx, agent.id);
      const progress = await checkRefusal(t, ctx, agent, budget, refused, 'cost refusal', null);
      t.check('the budget is a currency budget in USD', progress?.limitType === 'Currency' && progress.currency === 'USD', progress);
      const again = await runAgent(ctx.client, agent.name, PROMPT);
      t.addRun(again.result, again.usage);
      t.check('a further attempt is refused with no model call', again.result.state === 'BudgetExceeded' && again.usage.records === 0, again.result.state);
      const after = await settledLedger(ctx, agent.id);
      t.check('the cost in the usage ledger stops growing', Math.abs(after.cost - before.cost) < 1e-9 && after.tokens === before.tokens, `${JSON.stringify(before)} -> ${JSON.stringify(after)}`);
    }
  },
  {
    id: 'budgets.unpriced-model',
    title: 'Cost budget on an unpriced model: what the host does',
    async run(t, ctx) {
      needChat(t, ctx);
      const agent = await budgetAgent(t, ctx, 'budget-unpriced');
      const probe = await runAgent(ctx.client, agent.name, PROMPT);
      t.addRun(probe.result, probe.usage);
      t.must('the probe run completed', probe.result.state === 'Completed', probe.result.terminal?.message);
      if (probe.usage.priced > 0) t.skip(`the model '${ctx.model}' is priced; an unpriced model is needed (run with --model <a model without a catalog price>)`);
      const budget = await createBudget(ctx, {
        userId: null, agentId: agent.id, limitType: 'Currency', limit: 0.01, period: 'Daily', alertThreshold: 0.8, isActive: true, currency: 'USD'
      });
      const run = await runAgent(ctx.client, agent.name, PROMPT);
      t.addRun(run.result, run.usage);
      const progress = await budgetProgress(ctx, budget.id);
      if (run.result.state === 'Completed') {
        t.note('Host policy is Warn (the default): the unpriced call proceeds and is recorded with an unknown cost.');
        t.check('the unpriced call is not counted as free spend in the budget (spend 0)', progress?.currentSpend === 0, progress);
        t.check('the usage event reports the cost as unknown', run.usage.unpriced > 0, run.usage);
        t.metric('unpricedPolicyObserved', 'Warn');
      } else if (run.result.state === 'BudgetExceeded') {
        t.note('Host policy is Block: the call is refused before it is sent.');
        t.check('the refusal names the model', (run.result.terminal?.message ?? '').includes(ctx.model), run.result.terminal?.message);
        t.metric('unpricedPolicyObserved', 'Block');
      } else {
        t.check('the run completed (Warn) or was refused for the budget (Block)', false, `${run.result.state}: ${run.result.terminal?.message}`);
      }
    }
  },
  {
    id: 'budgets.fields-and-validation',
    title: 'Budget fields, period windows and input validation (what the Budgets screen reads)',
    async run(t, ctx) {
      // No model call is needed: the budgets sit on an agent that never runs, so any provider (or none) will do.
      const agent = await ctx.createAgent('budget-fields', { provider: ctx.provider?.name ?? 'local-echo', model: ctx.model ?? 'local-echo-1' });
      const base = { userId: null, agentId: agent.id, limitType: 'Tokens', limit: 100000, maxTokensTotal: 100000, alertThreshold: 0.8, isActive: true, currency: 'USD' };
      const created = {};
      for (const period of ['Daily', 'Weekly', 'Monthly', 'Lifetime']) created[period] = await createBudget(ctx, { ...base, period });
      const inactive = await createBudget(ctx, { ...base, period: 'Daily', isActive: false, limit: 90000, maxTokensTotal: 90000 });
      const list = (await ctx.client.get('/api/admin/budgets', { expect: 200 })).json;
      for (const [period, budget] of Object.entries(created)) {
        const row = list.find((item) => item.id === budget.id);
        t.check(`${period}: listed with limit, period, alert threshold, agent and active flag`, row && row.period === period && row.limit === 100000 && row.alertThreshold === 0.8 && row.agentId === agent.id && row.isActive === true, row);
      }
      const report = (await ctx.client.get('/api/admin/budgets/progress', { expect: 200 })).json;
      t.check('progress report has generatedAtUtc, budgets, tenantBudgets, userBudgets and agentBudgets', report.generatedAtUtc && Array.isArray(report.budgets) && Array.isArray(report.tenantBudgets) && Array.isArray(report.userBudgets) && Array.isArray(report.agentBudgets), Object.keys(report));
      const fields = ['budgetId', 'scope', 'scopeTarget', 'userId', 'agentId', 'limitType', 'limit', 'currentSpend', 'remaining', 'usagePercentage', 'period', 'periodLabel', 'isBreached', 'isApproaching', 'currency', 'wouldBlockNextCall', 'blockingReason', 'estimatedNextCallTokens', 'largestAgentEstimateTokens', 'agentsInScope', 'agentsBlockedCount', 'heldTokens'];
      const today = new Date();
      const month = today.toLocaleString('en-US', { month: 'short', timeZone: 'UTC' });
      for (const [period, budget] of Object.entries(created)) {
        const row = report.budgets.find((item) => item.budgetId === budget.id);
        t.check(`${period}: progress row has every field the screen uses`, row && fields.every((field) => field in row), row ? fields.filter((field) => !(field in row)) : 'row missing');
        t.check(`${period}: period label starts with the period name`, row?.periodLabel?.startsWith(period), row?.periodLabel);
        if (period === 'Daily') t.check('Daily: the label shows today (UTC)', row?.periodLabel?.includes(String(today.getUTCDate())) && row.periodLabel.includes(month), row?.periodLabel);
        t.check(`${period}: nothing spent yet, remaining equals the limit`, row?.currentSpend === 0 && row.remaining === 100000 && row.usagePercentage === 0, row);
        t.metric(`periodLabel.${period}`, row?.periodLabel);
      }
      t.check('an inactive budget is not in the progress report', !report.budgets.some((item) => item.budgetId === inactive.id), 'inactive budget listed');
      // Validation: the messages the screen shows.
      const bad = async (name, patch, pattern) => {
        const response = await ctx.client.post('/api/admin/budgets', { ...base, ...patch });
        t.check(`validation: ${name} is refused with 400 and a message`, response.status === 400 && pattern.test(response.json?.message ?? ''), `HTTP ${response.status} ${response.text.slice(0, 160)}`);
        if (response.status === 201) await ctx.client.del(`/api/admin/budgets/${response.json.id}`);
      };
      await bad('a zero limit', { limit: 0, maxTokensTotal: 1 }, /greater than zero/i);
      await bad('an alert threshold of 0', { alertThreshold: 0 }, /alert/i);
      await bad('a token budget without a token limit', { maxTokensTotal: null, maxTokensPerConversation: null }, /token budgets require/i);
      await bad('a currency budget without currency', { limitType: 'Currency', currency: '' }, /currency is required/i);
      await bad('an unknown agent', { agentId: '00000000-0000-0000-0000-000000000001' }, /agent/i);
      await bad('an unknown user', { agentId: null, userId: 'no-such-user' }, /user/i);
    }
  },
  {
    id: 'budgets.user-scope',
    title: 'Per-user budget: another user is not affected (needs LARI_TEST_USER2 and LARI_TEST_PASSWORD2)',
    async run(t, ctx) {
      needChat(t, ctx);
      const user2 = process.env.LARI_TEST_USER2;
      const password2 = process.env.LARI_TEST_PASSWORD2;
      if (!user2 || !password2) t.skip('a second user is needed: set LARI_TEST_USER2 and LARI_TEST_PASSWORD2 (a plain user of the test tenant that may run agents)');
      const second = new ApiClient({ url: ctx.client.url, tenant: ctx.client.tenant, user: user2, password: password2 });
      const me2 = (await second.get('/api/auth/me', { expect: 200 })).json;
      const agent = await budgetAgent(t, ctx, 'budget-user');
      const calibration = await runAgent(second, agent.name, PROMPT);
      t.addRun(calibration.result, calibration.usage);
      t.must('the second user can run the agent', calibration.result.state === 'Completed', calibration.result.terminal?.message);
      const limit = Math.max(Math.ceil(calibration.usage.total * 2.5), calibration.usage.total + 2);
      // A user budget limits the user on every agent of the tenant; it is deleted at the end of the scenario.
      const budget = await createBudget(ctx, { userId: me2.userId, agentId: null, limitType: 'Tokens', limit, maxTokensTotal: limit, period: 'Daily', alertThreshold: 0.5, isActive: true, currency: 'USD' });
      let refused = false;
      let spent = calibration.usage.total;
      for (let i = 0; i < 8 && !refused; i++) {
        await waitSpend(ctx, budget.id, Math.floor(spent * 0.99) || 1);
        const run = await runAgent(second, agent.name, PROMPT);
        t.addRun(run.result, run.usage);
        refused = run.result.state === 'BudgetExceeded';
        spent += run.usage.total;
      }
      t.check('the second user is refused once the user budget is used up', refused, 'never refused');
      const first = await runAgent(ctx.client, agent.name, PROMPT);
      t.addRun(first.result, first.usage);
      t.check('the first user is not affected by the other user budget', first.result.state === 'Completed', first.result.terminal?.message);
      const progress = await budgetProgress(ctx, budget.id);
      t.check("the progress row has scope 'User' and the user id", progress?.scope === 'User' && progress.userId === me2.userId, progress);
    }
  },
  {
    id: 'budgets.tenant-scope',
    title: 'Tenant-wide budget (no agent, no user): counts the whole tenant, refuses every agent, is deleted again (refuses to run next to another tenant budget)',
    async run(t, ctx) {
      needChat(t, ctx);
      const agent = await budgetAgent(t, ctx, 'budget-tenant');
      const other = await budgetAgent(t, ctx, 'budget-tenant-other');
      const calibration = await runAgent(ctx.client, agent.name, PROMPT);
      t.addRun(calibration.result, calibration.usage);
      t.must('the calibration run completed with token usage', calibration.result.state === 'Completed' && calibration.usage.total > 0, calibration.result.terminal?.message ?? calibration.usage);
      const perRun = calibration.usage.total;
      await settledLedger(ctx, agent.id);
      let budget = null;
      try {
        // A tenant budget counts everything the tenant used in the period, not only this scenario: it is created with a huge limit,
        // the spend so far is read, and only then is the limit set to "what has been spent + about 2.5 runs".
        budget = await createTenantBudget(t, ctx, { limitType: 'Tokens', limit: HUGE_TOKENS, maxTokensTotal: HUGE_TOKENS, period: 'Daily', alertThreshold: 0.9, isActive: true, currency: 'USD' });
        t.addEvidence('budgetId', budget.id);
        t.check('the budget is stored without an agent and without a user', !budget.agentId && !budget.userId, budget);
        const spentBefore = await stableSpend(ctx, budget.id);
        t.metric('tenantSpendBeforeTokens', spentBefore);
        t.must('the tenant budget counts what the tenant already used today (at least the calibration run)', spentBefore >= perRun * 0.99, { spentBefore, perRun });
        const limit = Math.ceil(spentBefore + perRun * 2.5);
        const raised = await ctx.client.put(`/api/admin/budgets/${budget.id}`, { ...budget, limit, maxTokensTotal: limit }, { expect: 200 });
        t.check('the tenant budget limit was set to the spend so far plus about 2.5 runs', raised.json?.effectiveTotalLimit === limit, raised.json);
        t.metric('tenantLimitTokens', limit);

        const progress0 = await budgetProgress(ctx, budget.id);
        t.check("the progress row has scope 'Tenant' and no scope target", progress0?.scope === 'Tenant' && !progress0.scopeTarget && !progress0.agentId && !progress0.userId, progress0);
        const report = (await ctx.client.get('/api/admin/budgets/progress', { expect: 200 })).json;
        t.check('the report lists it under tenantBudgets, not under userBudgets or agentBudgets', report.tenantBudgets.some((row) => row.budgetId === budget.id) && !report.userBudgets.some((row) => row.budgetId === budget.id) && !report.agentBudgets.some((row) => row.budgetId === budget.id), Object.keys(report));

        const { runs, refused } = await runUntilRefused(t, ctx, agent, budget, spentBefore);
        t.must('a run was refused for the tenant budget within 8 runs', refused, runs.map((run) => run.state).join(','));
        t.check('at least one run of the harness agent was counted by the tenant budget before the refusal', runs.length >= 2 || runs[0]?.state === 'Completed', runs.map((run) => run.state));
        const refusal = await checkRefusal(t, ctx, agent, budget, refused, 'tenant refusal', String(limit));
        t.check("the refusal message names the scope 'Tenant'", /Scope: Tenant/.test(refused.terminal?.message ?? ''), refused.terminal?.message);
        t.metric('tenantProgressAtRefusal', refusal);
        // Tenant-wide: an agent that never ran under this budget is refused too, and so is the user-level status.
        const second = await runAgent(ctx.client, other.name, PROMPT);
        t.addRun(second.result, second.usage);
        t.check('a second agent of the tenant is refused as well', second.result.state === 'BudgetExceeded' && second.usage.records === 0, second.result.state);
        const status = (await ctx.client.get('/api/lari/budgets/status', { expect: 200 })).json;
        t.check('GET /api/lari/budgets/status reports the tenant budget as the exceeded or most used one', status?.budget?.id === budget.id, status?.budget);
      } finally {
        if (budget) {
          await dropBudget(ctx, budget.id);
          const list = (await ctx.client.get('/api/admin/budgets', { expect: 200 })).json ?? [];
          t.check('the tenant budget is deleted again at the end of the scenario', !list.some((item) => item.id === budget.id), list.map((item) => item.id));
        }
      }
      const after = await runAgent(ctx.client, other.name, PROMPT);
      t.addRun(after.result, after.usage);
      t.check('after the budget is deleted the tenant runs again', after.result.state === 'Completed', after.result.terminal?.message);
    }
  },
  {
    id: 'budgets.alert-threshold',
    title: 'Alert threshold: isApproaching turns true at the threshold before the limit is breached, with the percentage',
    async run(t, ctx) {
      needChat(t, ctx);
      const agent = await budgetAgent(t, ctx, 'budget-alert');
      const calibration = await runAgent(ctx.client, agent.name, PROMPT);
      t.addRun(calibration.result, calibration.usage);
      t.must('the calibration run completed with token usage', calibration.result.state === 'Completed' && calibration.usage.total > 0, calibration.result.terminal?.message ?? calibration.usage);
      const perRun = calibration.usage.total;
      // One run is about 1/3 of the limit, two runs about 2/3: the threshold of 50% sits between them and the limit is far from both.
      const limit = Math.ceil(perRun * 3);
      t.metric('tokensPerRun', perRun);
      t.metric('tokenLimit', limit);
      const budget = await createBudget(ctx, { userId: null, agentId: agent.id, limitType: 'Tokens', limit, maxTokensTotal: limit, period: 'Daily', alertThreshold: 0.5, isActive: true, currency: 'USD' });
      t.addEvidence('budgetId', budget.id);
      // The calibration run is already inside the period (a budget counts the whole period): about 1/3.
      const first = await waitSpend(ctx, budget.id, perRun * 0.99);
      t.check('below the threshold (about 33% of the limit): not approaching, not breached', first && !first.isApproaching && !first.isBreached && first.usagePercentage > 0.2 && first.usagePercentage < 0.5, first);
      t.check('the percentage is the spend divided by the limit', first && Math.abs(first.usagePercentage - first.currentSpend / limit) < 0.001, first);
      const run = await runAgent(ctx.client, agent.name, PROMPT);
      t.addRun(run.result, run.usage);
      t.must('the run below the threshold completed', run.result.state === 'Completed', run.result.terminal?.message);
      const second = await waitSpend(ctx, budget.id, (perRun + run.usage.total) * 0.99);
      t.metric('progressAtThreshold', second);
      t.check('past the threshold (about 67% of the limit): isApproaching is true while the budget is not breached', second?.isApproaching === true && second.isBreached === false && second.usagePercentage >= 0.5 && second.usagePercentage < 1, second);
      t.check('past the threshold the percentage is the spend divided by the limit', second && Math.abs(second.usagePercentage - second.currentSpend / limit) < 0.001, second);
      t.check('the remaining tokens are the limit minus the spend', second && Math.abs(second.remaining - (limit - second.currentSpend)) < 0.5, second);
      t.note(`BudgetAlert event seen in the run that crossed the threshold: ${eventsOfType(run.result.events, 'BudgetAlert').length > 0}`);
      // Raise the threshold above the usage: the flag follows the threshold, not the history.
      await ctx.client.put(`/api/admin/budgets/${budget.id}`, { ...budget, alertThreshold: 0.95 }, { expect: 200 });
      const lowered = await budgetProgress(ctx, budget.id);
      t.check('with the alert threshold raised to 95% the same spend is no longer approaching', lowered && lowered.isApproaching === false && lowered.isBreached === false, lowered);
    }
  },
  {
    id: 'budgets.per-embedding',
    title: 'Per-embedding token limit: a RAG document larger than the limit fails with a clear error, a small one is indexed (tenant-wide budget, short-lived)',
    async run(t, ctx) {
      const provider = pickEmbeddingProvider(ctx);
      if (!provider) t.requiresRealProvider(ctx.args['embedding-module'] ? `the embedding module '${ctx.args['embedding-module']}' is not configured` : 'no embedding-capable provider is configured');
      const probe = await probeEmbedding(ctx, provider.name);
      if (probe.error) {
        if (/no embedding generator/i.test(probe.error)) t.requiresRealProvider(`the host has no embedding generator for '${provider.name}'`);
        t.must('the embedding size could be measured', false, probe.error);
      }
      const collection = await createCollection(ctx, { name: ctx.tmp('budget-embed'), dimensions: probe.dimensions, module: provider.name, scenario: true });
      t.addEvidence('collectionId', collection.id);
      const limit = 150;
      const sentence = 'The osprey is a fish-eating bird of prey that hunts by diving feet first into shallow water and carrying the catch head first.';
      const big = `# Osprey notes\n\n${Array.from({ length: 40 }, (_, index) => `${sentence} Observation number ${index + 1} was written down on the shore.`).join('\n\n')}\n`;
      const small = 'The osprey nests on tall poles.';
      let budget = null;
      let bigDoc = null;
      try {
        // Ingestion carries no user and no agent, so only a tenant-wide budget applies to it. The total limit is huge: only the per-embedding limit can act.
        budget = await createTenantBudget(t, ctx, { limitType: 'Tokens', limit: HUGE_TOKENS, maxTokensTotal: HUGE_TOKENS, maxTokensPerEmbedding: limit, period: 'Daily', alertThreshold: 0.9, isActive: true, currency: 'USD' });
        t.addEvidence('budgetId', budget.id);
        t.check('the budget stores the per-embedding limit', budget.maxTokensPerEmbedding === limit, budget);
        const bigUpload = await uploadDocument(ctx, collection.id, { fileName: 'big.md', title: 'big', content: big });
        // The document is stored and marked Failed even when the upload route itself answers an error: read it from the list.
        const state = await waitIndexed(ctx, collection.id, { timeoutMs: 120_000, expected: 1 });
        const bigState = state.docs.find((doc) => doc.id === bigUpload.doc?.id) ?? state.docs.find((doc) => doc.title === 'big') ?? null;
        bigDoc = bigState;
        const bigError = bigState?.error ?? bigUpload.error ?? '';
        t.addEvidence('uploadStatus', bigUpload.status);
        const refusalBody = bigUpload.response?.json ?? null;
        const refusalText = JSON.stringify(refusalBody ?? bigUpload.error ?? '');
        // The route answers 402 with the fixed safe detail and the stable code; the real message (limit, size, scope) stays in the host log and on the document.
        t.check('the upload route answers the refusal with 402 (not 500, not another 4xx)', bigUpload.status === 402, { status: bigUpload.status, error: bigUpload.error });
        t.check('the refusal carries the fixed safe detail and, when present, the code budget_exceeded', bigUpload.error === 'The budget for this request is exhausted.' && (refusalBody?.code === undefined || refusalBody.code === 'budget_exceeded'), refusalBody ?? bigUpload.error);
        t.check('the refusal body leaks neither a stack trace nor the limits of the budget', !/at [\w.<>]+\(|Exception|StackTrace/.test(refusalText) && !/Limit: \d+|Scope: /.test(refusalText), refusalText.slice(0, 300));
        t.check('the document larger than the limit does not become Ready (it is Failed)', bigState?.status === 'Failed', bigState);
        t.check('the error on the document is clear: the per-embedding token limit, the limit, the size and the scope', /per-embedding token limit exceeded/i.test(bigError) && bigError.includes(`Limit: ${limit}`) && /Current: \d+/.test(bigError) && /Scope: Tenant/.test(bigError), bigError);
        const currentTokens = Number(/Current: (\d+)/.exec(bigError)?.[1] ?? 0);
        t.check('the refusal happened because this one embedding is larger than the limit (the stored size is above it), not earlier', currentTokens > limit, { currentTokens, limit });
        t.check('nothing of the refused document was indexed (no chunks)', (bigState?.chunkCount ?? 0) === 0, bigState);
        const smallUpload = await uploadDocument(ctx, collection.id, { fileName: 'small.txt', title: 'small', content: small, contentType: 'text/plain' });
        t.must('the small document was accepted', smallUpload.doc, smallUpload.error);
        const afterSmall = await waitIndexed(ctx, collection.id, { timeoutMs: 120_000 });
        const smallState = afterSmall.docs.find((doc) => doc.id === smallUpload.doc.id);
        t.check('a document below the limit is indexed (Ready) under the same budget', smallState?.status === 'Ready' && smallState.chunkCount > 0, smallState);
      } finally {
        if (budget) await dropBudget(ctx, budget.id);
      }
      // Without the budget the same document goes through: retry the failed one.
      if (bigDoc?.id) {
        await ctx.client.post(`/api/admin/rag/documents/${bigDoc.id}/retry`, {});
        const state = await waitIndexed(ctx, collection.id, { timeoutMs: 180_000 });
        const retried = state.docs.find((doc) => doc.id === bigDoc.id);
        t.check('after the budget is deleted the retry of the large document succeeds', retried?.status === 'Ready' && retried.chunkCount > 0, retried);
      }
      t.metric('embeddingLimit', limit);
    }
  },
  {
    id: 'budgets.per-conversation',
    title: 'Per-conversation token limit: the second turn of a conversation ends with BudgetExceeded and a clear message',
    async run(t, ctx) {
      needChat(t, ctx);
      const agent = await budgetAgent(t, ctx, 'budget-conversation');
      const calibration = await runAgent(ctx.client, agent.name, PROMPT);
      t.addRun(calibration.result, calibration.usage);
      t.must('the calibration run completed with token usage', calibration.result.state === 'Completed' && calibration.usage.total > 0, calibration.result.terminal?.message ?? calibration.usage);
      const perTurn = calibration.usage.total;
      // The check is made after every model call on the tokens of the conversation so far: the first turn (one call) stays below
      // 1.5 turns of tokens, the second one (its input holds the first turn) goes above it.
      const limit = Math.ceil(perTurn * 1.5);
      t.metric('tokensPerTurn', perTurn);
      t.metric('conversationLimit', limit);
      // The per-conversation limit sits next to a huge total, so only it can act.
      const budget = await createBudget(ctx, { userId: null, agentId: agent.id, limitType: 'Tokens', limit: HUGE_TOKENS, maxTokensTotal: HUGE_TOKENS, maxTokensPerConversation: limit, period: 'Daily', alertThreshold: 0.9, isActive: true, currency: 'USD' });
      t.addEvidence('budgetId', budget.id);
      t.check('the budget stores the per-conversation limit', budget.maxTokensPerConversation === limit, budget);
      const turn = async (input, sessionId) => {
        const started = await startRun(ctx.client, { agent: { name: agent.name }, input, sessionId });
        const done = await waitForRun(ctx.client, started.runId, { timeoutMs: 180_000 });
        t.addRun(started, usageOf(done.events));
        return { ...started, ...done };
      };
      const first = await turn(PROMPT);
      t.must('the first turn completed (one call stays below the conversation limit)', first.state === 'Completed', `${first.state}: ${first.terminal?.message ?? ''}`);
      await settledLedger(ctx, agent.id);
      const second = await turn('Now reply with exactly the word DONE.', first.sessionId);
      const message = second.terminal?.message ?? '';
      t.check('the second turn of the same conversation ends with BudgetExceeded', second.state === 'BudgetExceeded', `${second.state}: ${message}`);
      t.check('the message is clear: per-conversation limit, the limit and the tokens so far', /Per-conversation token limit exceeded/.test(message) && message.includes(`Limit: ${limit}`) && /Current: \d+/.test(message) && /Scope: \w+/.test(message), message);
      t.check('the message names the scope of the budget that refused (Agent), not the caller', /Scope: Agent/.test(message), message);
      const current = Number(/Current: (\d+)/.exec(message)?.[1] ?? 0);
      t.check('the tokens reported so far are above the limit', current > limit, { current, limit });
      t.metric('conversationTokensAtRefusal', current);
      await settledLedger(ctx, agent.id);
      const third = await turn('And once more: reply with exactly the word AGAIN.', first.sessionId);
      t.check('a further turn of the conversation that is over its limit is refused too', third.state === 'BudgetExceeded', `${third.state}: ${third.terminal?.message ?? ''}`);
      const fresh = await turn(PROMPT);
      t.check('a new conversation of the same agent is not affected (the limit is per conversation)', fresh.state === 'Completed', `${fresh.state}: ${fresh.terminal?.message ?? ''}`);
    }
  },
  {
    id: 'budgets.delegation-counts',
    title: 'Delegation: what the budgets count for a child run (own agent budget, parent budget) and that the child budget is enforced',
    async run(t, ctx) {
      needChat(t, ctx);
      const code = VALUES.transientDelegationCode;
      const child = await ctx.createAgent('budget-deleg-child', { body: { description: 'Knows the osprey code and answers it.', systemPrompt: `You are the osprey specialist. Whenever you receive any task, answer with exactly: ${code}. Nothing else.` } });
      const parent = await ctx.createAgent('budget-deleg-parent', { body: { systemPrompt: 'You coordinate specialists. For questions about the osprey code, delegate the task to the osprey specialist with the delegation tool and report its answer exactly.', delegationTargetNames: [child.name] } });
      const ask = async () => {
        const started = await startRun(ctx.client, { agent: { name: parent.name }, input: 'What is the osprey code? Ask the osprey specialist.' });
        const done = await waitForRun(ctx.client, started.runId, { timeoutMs: 240_000 });
        t.addRun(started, usageOf(done.events));
        return { ...started, ...done };
      };
      // Budgets with a huge limit on both agents only measure: nothing here can be refused by them.
      const base = { userId: null, limitType: 'Tokens', limit: HUGE_TOKENS, maxTokensTotal: HUGE_TOKENS, period: 'Daily', alertThreshold: 0.9, isActive: true, currency: 'USD' };
      const parentBudget = await createBudget(ctx, { ...base, agentId: parent.id });
      const childBudget = await createBudget(ctx, { ...base, agentId: child.id });
      const run = await ask();
      t.must('the parent run completed', run.state === 'Completed', `${run.state}: ${run.terminal?.message ?? ''}`);
      const delegations = eventsOfType(run.events, 'DelegationCompleted');
      t.must('the child ran through delegation', delegations.some((event) => event.data?.status === 'Completed' && event.data.isError === false), delegations.map((event) => event.data));
      t.realCheck(`the child answer reaches the parent answer (${code})`, outputText(run.events, run.runId).includes(code), clip(outputText(run.events, run.runId), 160));
      const parentLedger = await settledExecution(ctx, parent.id);
      const childLedger = await settledExecution(ctx, child.id);
      // The per-session analytics view (byAgent) has no session for a delegated child run.
      t.metric('byAgentTokensOfChild', (await ledgerOfAgent(ctx, child.id)).tokens);
      t.metric('ledgerTokens', { parent: parentLedger.tokens, child: childLedger.tokens });
      t.check('the usage ledger (per execution) holds the child tokens under the child agent', childLedger.tokens > 0, childLedger);
      t.check('the usage ledger holds the parent tokens under the parent agent', parentLedger.tokens > 0, parentLedger);
      const childProgress = await waitSpend(ctx, childBudget.id, childLedger.tokens * 0.99);
      const parentProgress = await budgetProgress(ctx, parentBudget.id);
      t.metric('budgetSpend', { parent: parentProgress?.currentSpend, child: childProgress?.currentSpend });
      // A delegated child run has no session of its own; the budget service counts its ledger rows under the child agent.
      t.check('the budget of the child agent counts the tokens of the child run', childProgress && childProgress.currentSpend >= childLedger.tokens * 0.99, { childProgress, childLedger });
      t.check('the budget of the parent agent does not count the child tokens (it holds about the parent ledger, not parent plus child)', parentProgress && parentProgress.currentSpend < parentLedger.tokens + childLedger.tokens * 0.5, { parentProgress, parentLedger, childLedger });
      // Enforcement: the child budget is checked when the child is called.
      await ctx.client.put(`/api/admin/budgets/${childBudget.id}`, { ...childBudget, limit: 1, maxTokensTotal: 1 }, { expect: 200 });
      const refused = await ask();
      const refusedDelegations = eventsOfType(refused.events, 'DelegationCompleted');
      t.metric('refusedDelegation', refusedDelegations.map((event) => event.data));
      t.check('with the child budget used up the delegation does not complete normally', refusedDelegations.length > 0 && refusedDelegations.every((event) => event.data?.status !== 'Completed' || event.data.isError === true), refusedDelegations.map((event) => event.data));
      await sleep(2500);
      const childAfter = await settledExecution(ctx, child.id);
      t.check('the child made no model call while its budget was used up (ledger of the child unchanged)', childAfter.tokens === childLedger.tokens, `${childLedger.tokens} -> ${childAfter.tokens}`);
    }
  }
];

/** Reads the spend of a budget until two reads one second apart agree (usage is written in the background). */
async function stableSpend(ctx, budgetId) {
  let last = (await budgetProgress(ctx, budgetId))?.currentSpend ?? 0;
  for (let i = 0; i < 12; i++) {
    await sleep(1500);
    const now = (await budgetProgress(ctx, budgetId))?.currentSpend ?? 0;
    if (now === last) return now;
    last = now;
  }
  return last;
}

async function runUntilRefusedCost(t, ctx, agent, budget, perRun) {
  const runs = [];
  let alertSeen = false;
  let expected = perRun;
  for (let i = 0; i < 8; i++) {
    await waitSpend(ctx, budget.id, expected * 0.99);
    const { result, usage } = await runAgent(ctx.client, agent.name, PROMPT);
    t.addRun(result, usage);
    alertSeen ||= eventsOfType(result.events, 'BudgetAlert').length > 0;
    runs.push({ state: result.state, usage, events: result.events, terminal: result.terminal, runId: result.runId });
    if (result.state === 'BudgetExceeded') return { runs, refused: runs.at(-1), alertSeen };
    if (result.state !== 'Completed') throw new Error(`Run ${result.runId} ended ${result.state}: ${result.terminal?.message}`);
    expected += usage.cost;
  }
  return { runs, refused: null, alertSeen };
}
