// Approvals of inline tool calls: a managed API tool that requires approval pauses the run; the decision goes through the
// same endpoints the UI uses. The tool of the base data (lari_demo_echo_approval, fixed marker) calls a stable public echo endpoint
// (LARI_ECHO_URL, default postman-echo.com); the run is made by the ops assistant of the base data.
import { callToolPrompt, useEchoTool } from '../lib/helpers.mjs';
import { useFixture } from '../lib/fixtures.mjs';
import { eventsOfType, outputText, startRun, toolCalls, waitForRun } from '../lib/runs.mjs';
import { usageOf } from '../lib/runs.mjs';

export const suite = 'approvals';

const NEEDS = ['tool:echo-approval', 'agent:ops-assistant'];

async function pausedRun(t, ctx) {
  const reason = ctx.chatUnavailableReason();
  if (reason) t.requiresRealProvider(reason);
  const { exposedName, marker, tool } = await useEchoTool(t, ctx, 'approval');
  const agent = await useFixture(t, ctx, 'agent:ops-assistant');
  const started = await startRun(ctx.client, { agent: { name: agent.name }, input: callToolPrompt(ctx, exposedName) });
  t.addEvidence('runId', started.runId);
  t.addEvidence('sessionId', started.sessionId);
  const paused = await waitForRun(ctx.client, started.runId, { stopAtApproval: true, timeoutMs: 120_000 });
  return { agent, exposedName, marker, tool, started, paused };
}

export const scenarios = [
  {
    id: 'approvals.approve',
    title: 'Inline approval: pause, inbox entry, approve through the UI endpoint, resume with the tool result cited',
    needs: NEEDS,
    async run(t, ctx) {
      const { exposedName, marker, started, paused } = await pausedRun(t, ctx);
      t.must('the run paused for approval', paused.paused, `${paused.state}: ${paused.terminal?.message ?? ''}`);
      const request = eventsOfType(paused.events, 'ApprovalRequested')[0];
      const toolCallId = request.data?.toolCallId;
      t.check('the ApprovalRequested event carries the tool call id, tool name and risk', Boolean(toolCallId) && request.data.toolName === exposedName && Boolean(request.data.risk), request.data);
      t.check('the approval event carries the activity label of the tool', request.data?.annotation === 'Calling the echo endpoint', request.data?.annotation);
      t.check('the tool did not run before the decision', eventsOfType(paused.events, 'ToolCallStarted').length === 0, 'ToolCallStarted before approval');
      t.addEvidence('toolCallId', toolCallId);

      const list = (await ctx.client.get('/api/lari/runs?limit=20', { expect: 200 })).json;
      const row = (list.items ?? []).find((item) => item.runId === started.runId);
      t.check('the run list shows the run as waiting for approval', row?.state === 'WaitingForApproval', row?.state);
      const pending = (await ctx.client.get('/api/lari/approvals/pending?limit=100', { expect: 200 })).json;
      const entry = (pending.items ?? []).find((item) => item.runId === started.runId);
      t.check('the pending list (the inbox) holds the call', Boolean(entry) && entry.toolCallId === toolCallId, pending.total);
      t.check('the inbox entry can be approved by this account', entry?.canApprove === true, entry);

      const approve = await ctx.client.post(`/api/lari/runs/${started.runId}/approvals/${encodeURIComponent(toolCallId)}/approve`, {}, { expect: 200 });
      t.check('the approve endpoint reports that the run continues', /approved/i.test(approve.json?.message ?? ''), approve.json);
      const done = await waitForRun(ctx.client, started.runId, { timeoutMs: 180_000 });
      t.addRun({ runId: started.runId, sessionId: started.sessionId }, usageOf(done.events));
      t.must('the run completed after the approval', done.state === 'Completed', `${done.state}: ${done.terminal?.message ?? ''}`);
      const calls = toolCalls(done.events).filter((call) => call.name === exposedName);
      t.check('the tool ran once and succeeded', calls.length === 1 && calls[0].isError === false, calls);
      t.check('the tool result is the echo of the marker', (calls[0]?.result ?? '').includes(marker), 'marker missing in the tool result');
      t.check('the answer cites the tool result (the marker)', outputText(done.events).includes(marker), outputText(done.events).slice(0, 300));
      const history = (await ctx.client.get('/api/lari/approvals/history?limit=100', { expect: 200 })).json;
      const decided = (history.items ?? []).find((item) => item.runId === started.runId);
      t.check('the history records the decision as approved with the deciding user', decided?.decision === 'approved' && Boolean(decided.decidedBy), decided);
      const again = await ctx.client.post(`/api/lari/runs/${started.runId}/approvals/${encodeURIComponent(toolCallId)}/approve`, {});
      t.check('a second decision on the same call is refused (4xx), not applied twice', again.status >= 400 && again.status < 500, `HTTP ${again.status}`);
    }
  },
  {
    id: 'approvals.reject',
    title: 'Inline approval, deny path: the call does not run and the run reports the rejection',
    needs: NEEDS,
    async run(t, ctx) {
      const { exposedName, marker, started, paused } = await pausedRun(t, ctx);
      t.must('the run paused for approval', paused.paused, `${paused.state}: ${paused.terminal?.message ?? ''}`);
      const toolCallId = eventsOfType(paused.events, 'ApprovalRequested')[0].data?.toolCallId;
      const reject = await ctx.client.post(`/api/lari/runs/${started.runId}/approvals/${encodeURIComponent(toolCallId)}/reject?reason=${encodeURIComponent('rejected by the validation harness')}`, {}, { expect: 200 });
      t.check('the reject endpoint reports that the run continues', /reject/i.test(reject.json?.message ?? ''), reject.json);
      const done = await waitForRun(ctx.client, started.runId, { timeoutMs: 180_000 });
      t.addRun({ runId: started.runId, sessionId: started.sessionId }, usageOf(done.events));
      t.check('the run ends (completed) after the rejection', done.state === 'Completed', `${done.state}: ${done.terminal?.message ?? ''}`);
      const calls = toolCalls(done.events).filter((call) => call.name === exposedName);
      t.check('the tool never produced the echo result', !calls.some((call) => (call.result ?? '').includes(marker)), calls);
      t.check('the echo endpoint was not called (the marker is not in the answer)', !outputText(done.events).includes(marker), 'marker in the answer');
      const history = (await ctx.client.get('/api/lari/approvals/history?limit=100', { expect: 200 })).json;
      const decided = (history.items ?? []).find((item) => item.runId === started.runId);
      t.check('the history records the decision as rejected', decided?.decision === 'rejected', decided);
      t.realCheck('the model tells the user the call was rejected', /reject|denied|not (allowed|approved)|declin/i.test(outputText(done.events)), outputText(done.events).slice(0, 300));
    }
  }
];
