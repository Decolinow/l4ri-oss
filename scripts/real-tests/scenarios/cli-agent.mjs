// CLI agents (Claude Code with an Anthropic key and the cheapest Haiku model), end to end through the HTTP API:
//   cli.agent-registration       a CLI agent is created, stored, updated and deleted like any agent; every refusal has its message (no model call)
//   cli.stream-parsing           a plain prompt and (with LARI_CLI_WORKSPACE=1) a tool prompt: output deltas in order, the final text, tool events
//                                mapped, usage and cost with the Haiku catalogue price, no raw stream line in the answer, the event shape of a native run
//   cli.approvals-pause-resume   a write needs an approval: the run waits, the decision goes through the existing routes, the run resumes on the same
//                                run id and completes; the denial path; one more decision is refused
//   cli.cancel-and-budget        a running CLI run is cancelled cleanly and the next run starts; a waiting run is cancelled and its approval revoked;
//                                an agent token budget refuses the run before any process starts
// The suite skips (it never fails) on a host whose API has no Claude Code profile: see docs/runtime/cli-agents.md#docker-image-with-the-clis and
// `scripts/local-stack.sh update --cli-agents`. It never spends on a model that is not Haiku, and it holds no credential: the key of the Claude Code
// connection is the ApiKey of the Anthropic provider module (Admin > Modules, provider:anthropic), and the suite skips with that reason when the module
// has none. Environment: LARI_CLI_MODEL (a Haiku model id the profile offers), LARI_CLI_WORKSPACE=1 (the profile enables Workspace and Attachments: the
// tool and approval scenarios need it), LARI_CLI_ENV_KEY=1 (the connection carries its own key: do not skip on a module without one).
import { ensureAccount, loginAs } from '../lib/accounts.mjs';
import { CORE_ANSWER_TYPES, answerOf, providerKeyFailure, providerKeyReason, catalogPrices, cliRoute, cliAgentBody, createCliAgent, expectedCost, ledgerRows, nearly, pickRoute, pollEvents, rawStreamLeak, secretLeaks, shapeDifference, shapeProblems, typeSet, usageDetail, workspaceEnabled } from '../lib/cli.mjs';
import { createBudget } from '../lib/helpers.mjs';
import { useFixture } from '../lib/fixtures.mjs';
import { eventsOfType, startRun, toolCalls, uploadFile, waitForRun } from '../lib/runs.mjs';
import { clip } from '../lib/util.mjs';
import { scenarios as bridgeScenarios } from './cli-bridge.mjs';

export const suite = 'cli';

const GHOST = '00000000-0000-0000-0000-000000000009';
const VIEWER = 'lari-demo-tmp-cli-viewer';
const messageOf = (response) => response.json?.message ?? response.json?.detail ?? response.text ?? '';
const PONG = 'Reply with the single word PONG';
const MARKER = 'KESTREL-4417';
/** What a plain CLI prompt costs at most (USD); a run above it means something other than a tiny Haiku turn happened. */
const COST_CEILING = 0.05;

const needWorkspace = (t) => {
  if (!workspaceEnabled()) t.skip('the tool and approval scenarios need a profile with Workspace and Attachments enabled: set LARI_CLI_WORKSPACE=1 when the host runs with Runtime__CliAgents__Profiles__0__Workspace__Enabled and ...Attachments__Enabled (scripts/local-stack.sh update --cli-agents --cli-workspace)');
};

/** One run of a CLI agent to its end; the usage is added to the scenario report. */
async function runCli(t, ctx, agent, input, { timeoutMs = 240_000, ...start } = {}) {
  const started = await startRun(ctx.client, { agent: { id: agent.id }, input, ...start });
  const done = await waitForRun(ctx.client, started.runId, { timeoutMs });
  if (providerKeyFailure(done.events)) t.skip(providerKeyReason([{ name: 'anthropic', missing: ['ApiKey'] }], {}));
  const usage = usageDetail(done.events);
  t.addRun(started, { input: usage.input, output: usage.output, total: usage.input + usage.output, cost: usage.cost, priced: usage.records - usage.unpriced, unpriced: usage.unpriced });
  return { started, done, usage, answer: answerOf(done.events, started.runId) };
}

/** The write prompt of the approval scenarios: a fixed path and content, because an approval is consumed only by the identical request. */
const writePrompt = (path, content) => `Use your workspace_write_file tool exactly once to write the file ${path} with exactly this content: ${content}. If the write is rejected, do not try again: reply that it was rejected. After it succeeds, reply with the single word DONE.`;

export const scenarios = [
  {
    id: 'cli.agent-registration',
    title: 'A Claude Code agent registers like any agent: fields stored, every refusal named, anonymous 401 and a plain user 403, update keeps the type, delete removes it, no key in the catalog',
    needs: [],
    async run(t, ctx) {
      const { client } = ctx;
      // The catalog of profiles: ids and models, never a key, a path or an endpoint.
      t.check('GET /api/admin/agent-execution-options without a token is HTTP 401', (await client.get('/api/admin/agent-execution-options', { auth: false })).status === 401, 'not 401');
      const probe = await client.get('/api/admin/agent-execution-options');
      t.must('GET /api/admin/agent-execution-options answers a list (HTTP 200)', probe.status === 200 && Array.isArray(probe.json), `HTTP ${probe.status}`);
      t.check('the catalog carries no key, executable or endpoint', !/api_?key|executable|base_?url|secret/i.test(probe.text) && secretLeaks(probe.text).length === 0, clip(probe.text, 300));

      // Refusals that need no profile at all: an unknown type, a missing name, a native-only field on a CLI agent.
      const base = { name: ctx.tmp('cli-registration'), description: 'Real-world validation CLI agent.', systemPrompt: 'Test.', isEnabled: true, toolNames: [], knowledgeBases: [], tags: ['lari-demo-tmp'] };
      const refused = async (label, body, pattern) => {
        const response = await client.post('/api/admin/agents', body);
        t.check(`${label} is refused with HTTP 400 and a clear message`, response.status === 400 && pattern.test(messageOf(response)), `HTTP ${response.status} ${clip(messageOf(response), 200)}`);
        return response;
      };
      await refused('an unknown execution type', { ...base, executionKind: 'not-a-cli', modelId: 'x' }, /unknown agent execution type/i);
      await refused('an agent without a name', { ...base, name: ' ', executionKind: 'claude-code', modelId: 'x' }, /name and description are required/i);
      const none = await refused('a Claude Code agent on an unknown profile', { ...base, executionKind: 'claude-code', executionProfileId: 'lari-demo-tmp-no-such-profile', providerConnectionId: 'x', modelId: 'x' }, /not enabled on this server|execution profile is unavailable/i);
      t.check('the refusal never names a key, path or endpoint', secretLeaks(none.text).length === 0 && !/\/opt\/|https?:\/\//i.test(messageOf(none)), clip(messageOf(none), 200));

      const picked = pickRoute(probe.json, { wanted: process.env.LARI_CLI_MODEL });
      if (picked.reason) {
        t.skipCheck('create, store, update and delete a Claude Code agent', picked.reason);
        return;
      }

      // Permission rules: an anonymous caller and a plain user cannot register agents.
      t.check('POST /api/admin/agents without a token is HTTP 401', (await client.post('/api/admin/agents', cliAgentBody(picked, ctx.tmp('cli-registration')), { auth: false })).status === 401, 'not 401');
      await ensureAccount(t, ctx, VIEWER);
      const viewer = await loginAs(ctx, VIEWER);
      t.must('the plain account signs in', viewer.status === 200 && Boolean(viewer.json?.accessToken), `HTTP ${viewer.status}`);
      const asViewer = await client.post('/api/admin/agents', cliAgentBody(picked, ctx.tmp('cli-registration-viewer')), { token: viewer.json.accessToken });
      if (asViewer.status === 200 || asViewer.status === 201) await client.del(`/api/admin/agents/${asViewer.json.id}`);
      t.check('a user without lari.agents.manage cannot register a CLI agent (HTTP 403)', asViewer.status === 403, `HTTP ${asViewer.status}`);

      // The refusals of the selection, one by one (the messages come from the catalog and the agent validator).
      const ok = cliAgentBody(picked, ctx.tmp('cli-registration'));
      await refused('an unknown provider connection', { ...ok, providerConnectionId: 'lari-demo-tmp-no-such-connection' }, /provider connection is unavailable/i);
      await refused('a model the connection does not offer', { ...ok, modelId: 'gpt-5' }, /model is unavailable for this connection/i);
      await refused('an option-looking model', { ...ok, modelId: '--dangerously-skip-permissions' }, /model is unavailable for this connection/i);
      await refused('no model', { ...ok, modelId: '' }, /model is unavailable|select or enter a model/i);
      await refused('a reasoning effort on a CLI agent', { ...ok, reasoningEffort: 'High' }, /native model loop only/i);
      await refused('a response schema on a CLI agent', { ...ok, responseSchema: { name: 'x', schema: { type: 'object' }, strict: true } }, /native model loop only|output schema/i);
      await refused('provider options on a CLI agent', { ...ok, providerOptions: { temperature: '0.1' } }, /native model loop only/i);

      // Create, then the stored definition.
      const created = await client.post('/api/admin/agents', ok);
      t.must('a valid Claude Code agent is created (HTTP 200 or 201)', [200, 201].includes(created.status), `HTTP ${created.status} ${clip(messageOf(created), 300)}`);
      const agent = created.json;
      ctx.defer(`delete CLI agent ${ok.name}`, () => client.del(`/api/admin/agents/${agent.id}`));
      const stored = ((await client.get('/api/admin/agents', { expect: 200 })).json ?? []).find((item) => item.id === agent.id);
      t.check('the stored definition carries the execution type, profile, connection and Haiku model', stored?.executionKind === 'claude-code' && stored.executionProfileId === picked.profileId && stored.providerConnectionId === picked.connectionId && stored.modelId === picked.modelId, stored);
      t.check('the stored definition has no native provider (chatClientName empty) and is enabled', !stored?.chatClientName && stored?.isEnabled === true, stored?.chatClientName);
      t.check('the stored definition holds no secret', secretLeaks(JSON.stringify(stored)).length === 0, 'secret-like text in the agent');
      t.check('the chat agent selector lists the CLI agent', ((await client.get('/api/lari/agents', { expect: 200 })).json ?? []).some((row) => row.id === agent.id), 'not listed');

      // Update: the type is kept when the request does not name it; a refused update changes nothing.
      const { executionKind: _omitted, ...withoutKind } = ok;
      const updated = await client.put(`/api/admin/agents/${agent.id}`, { ...withoutKind, description: 'Updated by the real tests.', systemPrompt: 'Updated test prompt.' });
      t.check('an update that omits executionKind keeps the CLI type (HTTP 200) with a new version', updated.status === 200 && updated.json?.executionKind === 'claude-code' && updated.json.description === 'Updated by the real tests.' && updated.json.versionId !== stored?.versionId, `HTTP ${updated.status} ${clip(updated.json ?? messageOf(updated), 300)}`);
      const badUpdate = await client.put(`/api/admin/agents/${agent.id}`, { ...withoutKind, modelId: 'gpt-5' });
      t.check('an update to a model the connection does not offer is refused (HTTP 400)', badUpdate.status === 400 && /model is unavailable/i.test(messageOf(badUpdate)), `HTTP ${badUpdate.status} ${clip(messageOf(badUpdate), 200)}`);
      const afterBad = ((await client.get('/api/admin/agents', { expect: 200 })).json ?? []).find((item) => item.id === agent.id);
      t.check('the refused update left the agent as it was (model, description)', afterBad?.modelId === picked.modelId && afterBad.description === 'Updated by the real tests.', afterBad);

      // Delete.
      const removed = await client.del(`/api/admin/agents/${agent.id}`);
      t.check('DELETE answers HTTP 204 and the agent is gone from the list', removed.status === 204 && !((await client.get('/api/admin/agents', { expect: 200 })).json ?? []).some((item) => item.id === agent.id), `HTTP ${removed.status}`);
      t.check('deleting it again is HTTP 404, an unknown id too', (await client.del(`/api/admin/agents/${agent.id}`)).status === 404 && (await client.del(`/api/admin/agents/${GHOST}`)).status === 404, 'not 404');
    }
  },
  {
    id: 'cli.stream-parsing',
    title: 'Claude Code stream-json becomes the run events of a native agent: ordered deltas, final text, tool events, usage and Haiku cost, no raw line, same event shape',
    needs: ['agent:minimal'],
    async run(t, ctx) {
      const route = await cliRoute(t, ctx);
      const agent = await createCliAgent(ctx, route, 'stream');
      t.addEvidence('agentId', agent.id);
      t.metric('model', route.modelId);

      // 1. A plain prompt.
      const { started, done, usage, answer } = await runCli(t, ctx, agent, PONG);
      t.must('the CLI run completed', done.state === 'Completed', `${done.state}: ${done.terminal?.message ?? ''}`);
      const deltas = eventsOfType(done.events, 'OutputDeltaProduced');
      t.check('output deltas arrived (at least one) and the events are ordered (increasing sequence, RunStarted first, one terminal event last)', deltas.length >= 1 && shapeProblems(done.events, { outputOf: answer }).length === 0, shapeProblems(done.events, { outputOf: answer }));
      t.check('the final text is the answer asked for (PONG)', /^\W*PONG\W*$/i.test(answer.trim()), clip(answer, 200));
      t.check('RunCompleted carries the final response equal to the streamed deltas', done.terminal?.data?.output === answer && done.terminal.data.outputTruncated !== true, clip(done.terminal?.data, 300));
      const history = (await ctx.client.get(`/api/lari/sessions/${started.sessionId}/history`, { expect: 200 })).json ?? [];
      const visible = [answer, ...history.map((turn) => turn.content), done.terminal?.data?.output];
      t.check('no raw stream-json line or field reaches the answer, the history or the completion', visible.every((text) => rawStreamLeak(text) === null), visible.map(rawStreamLeak));
      t.check('no key, token or key header appears in any event of the run or in the answer', secretLeaks(JSON.stringify(done.events)).length === 0 && secretLeaks(answer).length === 0, secretLeaks(JSON.stringify(done.events)));

      // Usage and cost: tokens (cache included) from the result line, priced with the Haiku catalogue price.
      t.check('one usage record with non-zero tokens (cache parts included)', usage.records === 1 && usage.input + usage.output + usage.cacheRead + usage.cacheWrite > 0 && usage.output > 0, usage);
      t.check('the cost is known (not unpriced) and positive', usage.unpriced === 0 && usage.cost > 0, usage);
      t.check(`the cost of a tiny Haiku turn is below ${COST_CEILING} USD`, usage.cost < COST_CEILING, usage.cost);
      const price = await catalogPrices(ctx, route);
      if (price.prices) {
        const expected = expectedCost(usage, price.prices);
        t.check('the cost equals the catalogue Haiku price applied to input, output, cache read and cache write tokens (within 2%)', expected !== null && nearly(usage.cost, expected), { usage, expected, prices: price.prices, source: price.source });
        t.metric('haikuPrice', { per1mInput: price.prices.per_1m_input_tokens, per1mOutput: price.prices.per_1m_output_tokens, source: price.source });
      } else t.check(`the pricing overview lists ${route.modelId} for ${route.provider} with an effective price`, false, 'no price row: the cost would be unknown');
      t.metric('cliUsage', usage);
      const ledger = await ledgerRows(ctx, agent.id);
      t.check('the usage ledger holds the attempt for the claude-code executor, the anthropic provider and the Haiku model, at the cost of the event', ledger.records >= 1 && ledger.rows.every((row) => row.executor === 'claude-code' && String(row.provider).toLowerCase() === route.provider && row.model === route.modelId) && nearly(ledger.cost, usage.cost), ledger);

      // 2. The same prompt on a native agent: the same event shape.
      const reasonNative = ctx.chatUnavailableReason();
      if (reasonNative) t.skipCheck('the event shape equals that of a native agent run of the same prompt', `no native chat provider: ${reasonNative}`);
      else {
        const minimal = (await useFixture(t, ctx, 'agent:minimal')).raw;
        const native = await (async () => {
          const result = await startRun(ctx.client, { agent: { name: minimal.name }, input: PONG });
          const finished = await waitForRun(ctx.client, result.runId, { timeoutMs: 180_000 });
          const nativeUsage = usageDetail(finished.events);
          t.addRun(result, { input: nativeUsage.input, output: nativeUsage.output, total: nativeUsage.input + nativeUsage.output, cost: nativeUsage.cost, priced: nativeUsage.records - nativeUsage.unpriced, unpriced: nativeUsage.unpriced });
          return { finished, runId: result.runId, usage: nativeUsage };
        })();
        t.must('the native run of the same prompt completed', native.finished.state === 'Completed', native.finished.terminal?.message);
        const nativeAnswer = answerOf(native.finished.events, native.runId);
        t.check('the native run satisfies the same ordering invariants', shapeProblems(native.finished.events, { outputOf: nativeAnswer }).length === 0, shapeProblems(native.finished.events, { outputOf: nativeAnswer }));
        t.check(`both runs have the core answer events (${CORE_ANSWER_TYPES.join(', ')})`, CORE_ANSWER_TYPES.every((type) => typeSet(done.events).has(type) && typeSet(native.finished.events).has(type)), { cli: [...typeSet(done.events)], native: [...typeSet(native.finished.events)] });
        const difference = shapeDifference(done.events, native.finished.events);
        t.metric('eventTypeDifference', difference);
        t.check('the CLI run publishes no event type that a native run of a plain prompt does not (the tool events of a bridged call are the only allowed extra)', difference.cliOnly.every((type) => ['ToolCallRequested', 'ToolCallCompleted'].includes(type)), difference);
        const keysOf = (events) => Object.keys(events.find((event) => event.type === 'UsageRecorded')?.data ?? {}).sort();
        t.check('the usage event of the CLI run has the fields of the native one', keysOf(done.events).every((key) => keysOf(native.finished.events).includes(key)), { cli: keysOf(done.events), native: keysOf(native.finished.events) });
        t.check('both runs report the same terminal state and a final answer', native.finished.state === done.state && /pong/i.test(nativeAnswer), { native: clip(nativeAnswer, 100) });
      }
      t.skipCheck('malformed and unknown stream lines are tolerated and counted, never fatal', 'a real CLI cannot be made to print damaged lines: pinned by CliClaudeStreamToleranceTests, CliProcessSupervisorTests and CliRecordedFixtureTests (no network); the runner logs the count, never the content', 'skipped');

      // 3. A prompt that makes the CLI use a tool: it reads an attached file through the workspace tool of the bridge.
      if (!workspaceEnabled()) {
        t.skipCheck('the tool call and its result are mapped into the run events', 'set LARI_CLI_WORKSPACE=1 (a profile with Workspace and Attachments enabled): the CLI has no built-in tools, only the bridge');
        return;
      }
      const toolAgent = await createCliAgent(ctx, route, 'stream-tool');
      const { entry } = await uploadFile(ctx.client, 'lari-demo-tmp-cli-note.txt', `The archive access code is ${MARKER}.\n`);
      const tool = await runCli(t, ctx, toolAgent, 'An attached text file holds an access code. Read it with your workspace tools (workspace_read_file) and reply with the code only.', { fileContents: [entry] });
      t.must('the tool run completed', tool.done.state === 'Completed', `${tool.done.state}: ${tool.done.terminal?.message ?? ''}`);
      const calls = toolCalls(tool.done.events);
      const read = calls.find((call) => /workspace_(read_file|list_dir)/.test(call.name ?? ''));
      const completedAt = tool.done.events.findIndex((event) => event.type === 'ToolCallCompleted' && /workspace_(read_file|list_dir)/.test(event.data?.toolName ?? '') && event.data?.isError !== true);
      const requestedBefore = completedAt > 0 ? tool.done.events.slice(0, completedAt).filter((event) => event.type === 'ToolCallRequested') : [];
      // In current builds the Requested event carries the call id and name; before, only its message did. Either way a Requested precedes the Completed, and an id on it must match.
      const idsOnRequested = requestedBefore.map((event) => event.data?.toolCallId).filter(Boolean);
      t.check('the bridge call is mapped: ToolCallRequested then ToolCallCompleted of the same call, without an error', completedAt > 0 && requestedBefore.length > 0 && (idsOnRequested.length === 0 || idsOnRequested.includes(tool.done.events[completedAt].data.toolCallId)), tool.done.events.map((event) => event.type).join(','));
      t.check('the tool events are ordered with the rest of the run (no violation of the shape invariants)', shapeProblems(tool.done.events, { outputOf: tool.answer }).length === 0, shapeProblems(tool.done.events, { outputOf: tool.answer }));
      t.check(`the final text contains the code read from the file (${MARKER}); text of several turns is concatenated, so it is matched, not compared`, tool.answer.includes(MARKER), clip(tool.answer, 300));
      t.check('no raw stream line and no key in the tool run', rawStreamLeak(tool.answer) === null && secretLeaks(JSON.stringify(tool.done.events)).length === 0, clip(tool.answer, 200));
      t.check('the tool run has usage with a positive Haiku cost', tool.usage.records >= 1 && tool.usage.cost > 0 && tool.usage.cost < COST_CEILING && tool.usage.unpriced === 0, tool.usage);
      t.metric('toolRunTypes', [...typeSet(tool.done.events)].sort());
      t.metric('toolCall', read ? { name: read.name, isError: read.isError } : null);
    }
  },
  {
    id: 'cli.approvals-pause-resume',
    title: 'A CLI write needs an approval: the run waits (WaitingForApproval), the decision goes through the existing routes, the run resumes on the same run id; the denial path; a repeated decision is refused',
    needs: [],
    async run(t, ctx) {
      needWorkspace(t);
      const route = await cliRoute(t, ctx);
      const { client } = ctx;
      const agent = await createCliAgent(ctx, route, 'approvals');
      const approvalOf = async (id) => ((await client.get('/api/lari/cli-approvals', { expect: 200 })).json ?? []).find((row) => row.id === id);

      // Approve path.
      const path = 'notes/lari-demo-approval.txt';
      const content = 'approved by the real tests';
      const started = await startRun(client, { agent: { id: agent.id }, input: writePrompt(path, content) });
      t.addEvidence('runId', started.runId);
      t.addEvidence('sessionId', started.sessionId);
      const paused = await waitForRun(client, started.runId, { stopAtApproval: true, timeoutMs: 240_000 });
      t.must(`the run paused for an approval (${paused.state}${paused.terminal ? `: ${paused.terminal.message ?? ''}` : ''})`, paused.paused, paused.events.map((event) => event.type).join(','));
      const request = eventsOfType(paused.events, 'ApprovalRequested')[0];
      let approvalId = request.data?.toolCallId;
      t.check('ApprovalRequested names the write tool, the approval id, the risk and a summary with the path', Boolean(approvalId) && /workspace_write_file/.test(request.data.toolName ?? '') && Boolean(request.data.risk) && String(request.data.summary ?? '').includes(path), request.data);
      t.check('the event carries neither the arguments nor the file content, and no key', !JSON.stringify(request).includes(content) && secretLeaks(JSON.stringify(paused.events)).length === 0, clip(request.data, 300));
      t.check('no terminal event was published: the run waits', !paused.events.some((event) => ['RunCompleted', 'RunFailed', 'RunCancelled'].includes(event.type)), paused.events.map((event) => event.type).join(','));
      const row = (await client.get('/api/lari/runs?limit=20', { expect: 200 })).json?.items?.find((item) => item.runId === started.runId);
      t.check('the run list shows the run as WaitingForApproval', row?.state === 'WaitingForApproval', row?.state);
      const listed = await approvalOf(approvalId);
      t.check('the CLI approval list holds the request as pending, with the operation and a summary (no arguments)', listed?.state === 'pending' && /write/i.test(listed.operation ?? '') && !('arguments' in listed), listed);
      t.check('the first attempt was settled: its usage is on the run before the pause', usageDetail(paused.events).records >= 1, paused.events.map((event) => event.type).join(','));

      let approve = await client.post(`/api/lari/cli-approvals/${approvalId}/approve`, {});
      t.check('POST /api/lari/cli-approvals/{id}/approve answers HTTP 200 and starts the resume ({ resumed: true })', approve.status === 200 && approve.json?.resumed === true, `HTTP ${approve.status} ${clip(approve.json ?? messageOf(approve), 200)}`);
      const approvedIds = [approvalId];
      let last = paused.events.at(-1).sequence;
      let resumed = await waitForRun(client, started.runId, { timeoutMs: 240_000, stopAtApproval: true, afterSequence: last });
      const laterEvents = [...resumed.events];
      // The CLI may write something other than the approved request (a trailing newline, other words): the approval is then not consumed and the run asks again.
      // That is the model's decision, not a fault: the new request is approved too (twice at most) and the run is noted; the checks below apply to the last approval.
      for (let repeat = 1; resumed.paused && repeat <= 2; repeat++) {
        t.note(`the model changed the request after the approval (pause ${repeat + 1}): the new request was approved too`);
        const next = eventsOfType(resumed.events, 'ApprovalRequested').at(-1)?.data?.toolCallId;
        if (!next) break;
        approvalId = next;
        approvedIds.push(next);
        approve = await client.post(`/api/lari/cli-approvals/${approvalId}/approve`, {});
        last = resumed.events.at(-1).sequence;
        resumed = await waitForRun(client, started.runId, { timeoutMs: 240_000, stopAtApproval: true, afterSequence: last });
        laterEvents.push(...resumed.events);
      }
      if (resumed.paused) ctx.finding('A CLI run kept pausing after its approvals were given (the model changed the request three times); the scenario cannot complete it.');
      const all = [...paused.events, ...laterEvents];
      t.must(`the run completed on the same run id after the approval (${resumed.state}${resumed.terminal ? `: ${resumed.terminal.message ?? ''}` : ''})`, resumed.state === 'Completed', resumed.events.map((event) => event.type).join(','));
      const usage = usageDetail(all);
      t.addRun(started, { input: usage.input, output: usage.output, total: usage.input + usage.output, cost: usage.cost, priced: usage.records - usage.unpriced, unpriced: usage.unpriced });
      t.check('one terminal event, in order, with increasing sequences across the pause and the resume', shapeProblems(all).length === 0, shapeProblems(all));
      t.check('the write ran once and succeeded after the decision', toolCalls(all).filter((call) => /workspace_write_file/.test(call.name ?? '') && call.isError !== true).length >= 1, toolCalls(all));
      t.check('one usage record per attempt (two attempts: before the pause and after the resume), each priced', usage.records >= 2 && usage.unpriced === 0 && usage.cost < COST_CEILING, usage);
      const states = await Promise.all(approvedIds.map(async (id) => (await approvalOf(id))?.state));
      t.check('the approval is consumed (when the model repeated the request with changes, one of the approvals given is)', states.includes('consumed'), states);
      const consumedId = approvedIds[Math.max(0, states.indexOf('consumed'))];
      const again = await client.post(`/api/lari/cli-approvals/${consumedId}/approve`, {});
      t.check('a second decision on the same approval is refused (4xx), not applied twice', again.status >= 400 && again.status < 500, `HTTP ${again.status}`);
      t.check('the run-level route refuses it too (4xx)', (await client.post(`/api/lari/runs/${started.runId}/approvals/${encodeURIComponent(consumedId)}/approve`, {})).status >= 400, 'accepted');

      // Denial path.
      const deniedPath = 'notes/lari-demo-denied.txt';
      const deniedRun = await startRun(client, { agent: { id: agent.id }, input: writePrompt(deniedPath, 'must never be written') });
      t.addEvidence('runId', deniedRun.runId);
      const deniedPause = await waitForRun(client, deniedRun.runId, { stopAtApproval: true, timeoutMs: 240_000 });
      t.must('the second run paused for an approval', deniedPause.paused, `${deniedPause.state}: ${deniedPause.terminal?.message ?? ''}`);
      const deniedId = eventsOfType(deniedPause.events, 'ApprovalRequested')[0].data?.toolCallId;
      const reject = await client.post(`/api/lari/runs/${deniedRun.runId}/approvals/${encodeURIComponent(deniedId)}/reject?reason=${encodeURIComponent('rejected by the real tests')}`, {});
      t.check('the run-level reject route answers HTTP 200', reject.status === 200, `HTTP ${reject.status} ${clip(messageOf(reject), 160)}`);
      const deniedEnd = await waitForRun(client, deniedRun.runId, { timeoutMs: 240_000, stopAtApproval: true, afterSequence: deniedPause.events.at(-1).sequence });
      if (deniedEnd.paused) ctx.finding('A CLI run asked again after its approval was rejected (the prompt told it not to).');
      const deniedAll = [...deniedPause.events, ...deniedEnd.events];
      const deniedUsage = usageDetail(deniedAll);
      t.addRun(deniedRun, { input: deniedUsage.input, output: deniedUsage.output, total: deniedUsage.input + deniedUsage.output, cost: deniedUsage.cost, priced: deniedUsage.records - deniedUsage.unpriced, unpriced: deniedUsage.unpriced });
      t.check('the run ends in a terminal state after the rejection (Completed: the CLI is told and answers)', deniedEnd.state === 'Completed', `${deniedEnd.state}: ${deniedEnd.terminal?.message ?? ''}`);
      t.check('the rejected write never succeeded', !toolCalls(deniedAll).some((call) => /workspace_write_file/.test(call.name ?? '') && call.isError !== true), toolCalls(deniedAll));
      t.check('the approval record is rejected', (await approvalOf(deniedId))?.state === 'rejected', await approvalOf(deniedId));
      t.realCheck('the CLI tells the user the write was rejected', /reject|denied|declin|not (allowed|approved)/i.test(answerOf(deniedAll)), clip(answerOf(deniedAll), 200));
      t.check('one terminal event and ordered events on the denial path too', shapeProblems(deniedAll).length === 0, shapeProblems(deniedAll));
    }
  },
  {
    id: 'cli.cancel-and-budget',
    title: 'Cancel a running CLI run (clean end, the next run starts), cancel one that waits for an approval (approval revoked), and an agent token budget refuses the run before any process starts',
    needs: [],
    async run(t, ctx) {
      const route = await cliRoute(t, ctx);
      const { client } = ctx;
      const agent = await createCliAgent(ctx, route, 'cancel');

      // 1. Cancel while it streams.
      const run = await startRun(client, { agent: { id: agent.id }, input: 'Write the integers from 1 to 4000, separated by single spaces, and nothing else. Do not stop early.' });
      t.addEvidence('runId', run.runId);
      const streaming = await pollEvents(client, run.runId, (events) => events.some((event) => event.type === 'OutputDeltaProduced'), { timeoutMs: 120_000, intervalMs: 150 });
      if (!streaming.matched) t.note(`the run ended before any delta was seen (${streaming.ended ? 'finished' : 'timed out'}): the cancel race could not be exercised`);
      const cancelSentAt = Date.now();
      const cancel = await client.post(`/api/lari/runs/${run.runId}/cancel`, {});
      if (cancel.status === 409) {
        t.skipCheck('cancel of a run in flight', 'the run had already finished when the cancel arrived (HTTP 409): too fast to race on this model');
      } else {
        // The contract of a running run is HTTP 202 "Cancellation requested." (HTTP 200 is a run that waits, with no process).
        t.check('cancelling a running CLI run is HTTP 202 "Cancellation requested."', cancel.status === 202 && /cancellation requested/i.test(messageOf(cancel)), `HTTP ${cancel.status} ${clip(messageOf(cancel), 160)}`);
        const ended = await waitForRun(client, run.runId, { timeoutMs: 90_000 });
        const finishedBeforeCancel = ended.state === 'Completed' && Date.parse(ended.terminal?.timestamp ?? '') < cancelSentAt;
        if (finishedBeforeCancel) {
          t.skipCheck('cancel of a run in flight', `the run completed (${ended.terminal.timestamp}) before the cancel was sent: too fast to race on this model`);
        }
        if (!finishedBeforeCancel) t.check('the run ends Cancelled with exactly one terminal event (RunCancelled), and nothing is published after it', ended.state === 'Cancelled' && shapeProblems(ended.events).length === 0, `${ended.state} ${shapeProblems(ended.events).join('; ')}`);
        if (!finishedBeforeCancel) t.check('no RunCompleted or RunFailed was published for the cancelled run', !ended.events.some((event) => ['RunCompleted', 'RunFailed'].includes(event.type)), ended.events.map((event) => event.type).join(','));
        const usage = usageDetail(ended.events);
        t.addRun(run, { input: usage.input, output: usage.output, total: usage.input + usage.output, cost: usage.cost, priced: usage.records - usage.unpriced, unpriced: usage.unpriced });
        t.check('cancelling it again is HTTP 409', (await client.post(`/api/lari/runs/${run.runId}/cancel`, {})).status === 409, 'not 409');
        // The process is gone and its slot free: the next run on the same agent starts and completes. (No orphan check is possible through the API;
        // the process-tree kill is pinned by CliProcessSupervisorTests.)
        const next = await runCli(t, ctx, agent, PONG);
        t.check('the next run on the same agent completes right after the cancel', next.done.state === 'Completed' && /pong/i.test(next.answer), `${next.done.state}: ${next.done.terminal?.message ?? ''}`);
      }

      // 2. Cancel a run that waits for an approval.
      if (!workspaceEnabled()) t.skipCheck('cancel of a CLI run that waits for an approval', 'set LARI_CLI_WORKSPACE=1');
      else {
        const waiting = await startRun(client, { agent: { id: agent.id }, input: writePrompt('notes/lari-demo-cancelled.txt', 'never written') });
        t.addEvidence('runId', waiting.runId);
        const paused = await waitForRun(client, waiting.runId, { stopAtApproval: true, timeoutMs: 240_000 });
        t.must('the run paused for an approval', paused.paused, `${paused.state}: ${paused.terminal?.message ?? ''}`);
        const approvalId = eventsOfType(paused.events, 'ApprovalRequested')[0].data?.toolCallId;
        const cancelled = await client.post(`/api/lari/runs/${waiting.runId}/cancel`, {});
        t.check('cancelling the waiting run is HTTP 200', cancelled.status === 200, `HTTP ${cancelled.status} ${clip(messageOf(cancelled), 160)}`);
        const end = await waitForRun(client, waiting.runId, { timeoutMs: 60_000, afterSequence: paused.events.at(-1).sequence });
        t.check('the waiting run ends Cancelled', end.state === 'Cancelled', end.state);
        const row = ((await client.get('/api/lari/cli-approvals', { expect: 200 })).json ?? []).find((item) => item.id === approvalId);
        t.check('its approval is revoked, so a later decision cannot run the write', ['revoked', 'rejected', 'expired'].includes(row?.state), row);
        const late = await client.post(`/api/lari/cli-approvals/${approvalId}/approve`, {});
        t.check('a decision after the cancel is refused (4xx)', late.status >= 400 && late.status < 500, `HTTP ${late.status}`);
        const usage = usageDetail([...paused.events, ...end.events]);
        t.addRun(waiting, { input: usage.input, output: usage.output, total: usage.input + usage.output, cost: usage.cost, priced: usage.records - usage.unpriced, unpriced: usage.unpriced });
      }

      // 3. A token budget of the agent refuses the run at admission: no process, no usage, no cost.
      const budgetAgent = await createCliAgent(ctx, route, 'budget');
      const budget = await createBudget(ctx, { userId: null, agentId: budgetAgent.id, limitType: 'Tokens', limit: 1, maxTokensTotal: 1, period: 'Daily', alertThreshold: 0.8, isActive: true, currency: 'USD' });
      t.addEvidence('budgetId', budget.id);
      const refused = await runCli(t, ctx, budgetAgent, 'Count slowly from 1 to 50 and explain each number in a sentence.');
      t.check('a token budget below the admission estimate refuses the CLI run (BudgetExceeded)', refused.done.state === 'BudgetExceeded', `${refused.done.state}: ${refused.done.terminal?.message ?? ''}`);
      t.check('the refusal names the budget and the run produced no output and no usage (no process started)', /budget/i.test(refused.done.terminal?.message ?? '') && eventsOfType(refused.done.events, 'OutputDeltaProduced').length === 0 && refused.usage.records === 0, { message: refused.done.terminal?.message, types: refused.done.events.map((event) => event.type) });
      t.check('the refused run is ordered like any native refusal (one terminal event)', shapeProblems(refused.done.events, { requireStart: false }).length === 0, shapeProblems(refused.done.events, { requireStart: false }));
      const ledger = await ledgerRows(ctx, budgetAgent.id, { minRecords: 1, timeoutMs: 4000 });
      t.check('the ledger holds no cost for the refused run', ledger.cost === 0, ledger);
      t.skipCheck('a budget that is reached while the CLI runs stops the attempt', 'the per-attempt cap (MaxTokensPerAttempt, CapFromBudget, the metering gateway) is profile configuration and the CLI reports usage at the end of a turn: pinned by CliCapFromBudgetTests, CliMeteringGatewayTests and CliGatewayIntegrationTests');
    }
  }
  ,...bridgeScenarios
];
