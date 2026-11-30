// Background tool actions: a Background-mode API tool answers at once with an action id; the action waits in the
// approvals inbox, runs in the executor after approval, and a NEW run reads its result with get_background_action.
import { callToolPrompt, useEchoTool } from '../lib/helpers.mjs';
import { useFixture } from '../lib/fixtures.mjs';
import { eventsOfType, outputText, startRun, toolCalls, usageOf, waitForRun } from '../lib/runs.mjs';

export const suite = 'background';

// The Background-mode echo tool (fixed marker) and the ops assistant (which also carries get_background_action and list_background_actions) are base data.
const NEEDS = ['tool:echo-background', 'agent:ops-assistant'];

async function requestAction(t, ctx) {
  const reason = ctx.chatUnavailableReason();
  if (reason) t.requiresRealProvider(reason);
  const { exposedName, marker, tool } = await useEchoTool(t, ctx, 'background');
  const agent = await useFixture(t, ctx, 'agent:ops-assistant');
  const started = await startRun(ctx.client, { agent: { name: agent.name }, input: callToolPrompt(ctx, exposedName, 'then report the action id from its result') });
  const done = await waitForRun(ctx.client, started.runId, { timeoutMs: 180_000 });
  t.addRun(started, usageOf(done.events));
  t.must('the requesting run completed (it does not wait for the action)', done.state === 'Completed', `${done.state}: ${done.terminal?.message ?? ''}`);
  const call = toolCalls(done.events).find((entry) => entry.name === exposedName);
  let payload = null;
  try {
    payload = JSON.parse(call?.result ?? 'null');
  } catch {
    payload = null;
  }
  t.must('the tool call answered with an action id and status PendingApproval', payload?.actionId && payload.status === 'PendingApproval', call?.result);
  t.check('the trace carries a BackgroundActionRequested event', eventsOfType(done.events, 'BackgroundActionRequested').length > 0, done.events.map((event) => event.type).join(','));
  t.addEvidence('actionId', payload.actionId);
  return { agent, exposedName, marker, tool, started, done, actionId: payload.actionId };
}

async function getAction(ctx, actionId) {
  return (await ctx.client.get(`/api/lari/approvals/background/${actionId}`, { expect: 200 })).json.action;
}

async function waitStatus(ctx, actionId, statuses, timeoutMs = 90_000) {
  let action = null;
  await ctx.until(async () => {
    action = await getAction(ctx, actionId);
    return statuses.includes(action.status);
  }, { timeoutMs, intervalMs: 1000 });
  return action;
}

export const scenarios = [
  {
    id: 'background.approve-and-read',
    title: 'Background action: pending in the inbox, approve, executor runs it, a new run reads the result',
    needs: NEEDS,
    async run(t, ctx) {
      const { agent, marker, started, actionId } = await requestAction(t, ctx);
      const pending = (await ctx.client.get('/api/lari/approvals/background?view=pending&limit=100', { expect: 200 })).json;
      const entry = (pending.items ?? []).find((item) => item.id === actionId);
      t.check('the inbox (background, pending view) lists the action with its run and agent', Boolean(entry) && entry.runId === started.runId && entry.agentName === agent.name && entry.status === 'PendingApproval', entry);
      t.check('the entry can be approved and cancelled by this account', entry?.canApprove === true && entry?.canCancel === true, entry);
      const approve = await ctx.client.post(`/api/lari/approvals/background/${actionId}/approve`, {}, { expect: 200 });
      t.check('approve answers that it will run in the background', /background/i.test(approve.json?.message ?? ''), approve.json);
      const action = await waitStatus(ctx, actionId, ['Succeeded', 'Failed', 'Rejected', 'Cancelled', 'Expired']);
      t.must('the executor ran the action to Succeeded', action.status === 'Succeeded', `${action.status}: ${action.error ?? ''}`);
      t.check('the action result is the echo of the marker', (action.result ?? '').includes(marker), (action.result ?? '').slice(0, 200));
      t.check('the action records who decided and when it started and finished', Boolean(action.decidedBy && action.startedAt && action.finishedAt && action.attempts >= 1), action);
      const history = (await ctx.client.get('/api/lari/approvals/background?view=history&limit=100', { expect: 200 })).json;
      t.check('the action moved to the history view', (history.items ?? []).some((item) => item.id === actionId), history.items?.length);

      // A NEW run (a new session) reads the result through get_background_action and lists actions.
      const prompt = ctx.offline ? 'List my background actions. tool:list_background_actions' : `Call get_background_action with actionId ${actionId} and quote the marker value found in the result.`;
      const reader = await startRun(ctx.client, { agent: { name: agent.name }, input: prompt });
      const read = await waitForRun(ctx.client, reader.runId, { timeoutMs: 180_000 });
      t.addRun(reader, usageOf(read.events));
      t.must('the reading run completed', read.state === 'Completed', `${read.state}: ${read.terminal?.message ?? ''}`);
      t.check('the reading run is a different run and session', reader.runId !== started.runId && reader.sessionId !== started.sessionId, 'same run or session');
      const reads = toolCalls(read.events).filter((call) => ['get_background_action', 'list_background_actions'].includes(call.name));
      t.check('the run called the background-action tool', reads.length > 0 && reads.every((call) => call.isError === false), reads);
      if (ctx.offline) {
        t.check('list_background_actions lists the action', (reads[0]?.result ?? '').includes(actionId), reads[0]?.result);
        t.skipCheck('get_background_action by id with the marker cited', 'the offline provider cannot pass arguments to a tool', 'requires-real-provider');
      } else {
        t.check('get_background_action returned the result and the answer cites the marker', (reads[0]?.result ?? '').includes(marker) && outputText(read.events).includes(marker), outputText(read.events).slice(0, 300));
        const listRun = await startRun(ctx.client, { agent: { name: agent.name }, input: 'Call list_background_actions once and tell me how many actions it lists.' });
        const listed = await waitForRun(ctx.client, listRun.runId, { timeoutMs: 180_000 });
        t.addRun(listRun, usageOf(listed.events));
        t.check('list_background_actions was called and lists the action', toolCalls(listed.events).some((call) => call.name === 'list_background_actions' && (call.result ?? '').includes(actionId)), listed.events.map((event) => event.type).join(','));
      }
    }
  },
  {
    id: 'background.deny',
    title: 'Background action: deny path',
    needs: NEEDS,
    async run(t, ctx) {
      const { actionId } = await requestAction(t, ctx);
      const denied = await ctx.client.post(`/api/lari/approvals/background/${actionId}/deny`, { reason: "denied by the validation harness" });
      t.check('deny is accepted', denied.status === 200, `HTTP ${denied.status} ${denied.text.slice(0, 160)}`);
      const action = await getAction(ctx, actionId);
      t.check('the action is Rejected (denied) and never started', action.status === 'Rejected' && !action.startedAt, action);
      t.check('the decision reason is stored', /harness/.test(action.decisionReason ?? ''), action.decisionReason);
      const again = await ctx.client.post(`/api/lari/approvals/background/${actionId}/approve`, {});
      t.check('a rejected action cannot be approved afterwards (4xx)', again.status >= 400 && again.status < 500, `HTTP ${again.status}`);
    }
  },
  {
    id: 'background.cancel',
    title: 'Background action: cancel path',
    needs: NEEDS,
    async run(t, ctx) {
      const { actionId } = await requestAction(t, ctx);
      const cancelled = await ctx.client.post(`/api/lari/approvals/background/${actionId}/cancel`, { reason: "cancelled by the validation harness" });
      t.check('cancel is accepted', cancelled.status === 200, `HTTP ${cancelled.status} ${cancelled.text.slice(0, 160)}`);
      const action = await getAction(ctx, actionId);
      t.check('the action is Cancelled and never ran', action.status === 'Cancelled' && !action.startedAt, action);
      const pending = (await ctx.client.get('/api/lari/approvals/background?view=pending&limit=100', { expect: 200 })).json;
      t.check('a cancelled action is no longer pending', !(pending.items ?? []).some((item) => item.id === actionId), 'still pending');
    }
  }
];
