// Hooks: the `hooks` of an agent (POST/PUT /api/admin/agents), what the host accepts at definition time and what a run does with them.
// docs/runtime/hooks-and-placeholders.md: an ExecuteTool hook calls a tool through the tool pipeline after an event was published, a
// Condition is a closed grammar, a hook that fails never changes the run, a tool that needs approval is refused, and a command hook
// is opt-in twice (a host allowlist and the tenant in Runtime:Hooks:CommandHookTenants).
//
// What a client can observe: every hook that runs reports itself as run events (HookStarted, then HookCompleted or HookFailed, with the
// hook name, the trigger, the action, the target, the duration, the outcome and a short redacted error), so the scenarios assert on those
// events. A hook's own tool call is still NOT a ToolCallStarted/ToolCallCompleted event and carries no session. The audit entry a
// `search_memory` hook writes (a unique query in GET /api/admin/memory-policy/audit) stays as the secondary witness that the tool really
// ran. A "did not fire" check is made only after the same agent proved that a matching hook does fire (a positive control), so it never
// passes vacuously. Hook events of RunCompleted, RunFailed or RunCancelled hooks come after the terminal event and are not read here.
//
// The agents are transient (`lari-demo-tmp-hook-*`). A run that only needs events uses the offline local-echo provider when the
// host has it (no tokens); otherwise the chat provider of the run with the smallest possible request. Never run on a host that has
// a real command allowlist for the test tenant: the command scenario skips there.
import { ApiError } from '../lib/client.mjs';
import { ECHO_URL } from '../fixtures/manifest.mjs';
import { tmpIdent, useFixture } from '../lib/fixtures.mjs';
import { HOOK_LIMITS, HOOK_REPORT_EVENTS, PER_DELTA_EVENTS, auditHits, hookDef, hookRuns, invalidConditions, manyHooks, probeHook, probeMarker, triggerPrompt, validConditions } from '../lib/hook-cases.mjs';
import { eventsOfType, outputText, startRun, toolCalls, usageOf, waitForRun } from '../lib/runs.mjs';
import { clip } from '../lib/util.mjs';

export const suite = 'hooks';

const DATETIME = 'get_current_datetime';

/** The chat provider of a hook run: local-echo when the host has it (events only, no tokens), else the provider of the run. */
function runTarget(t, ctx) {
  const local = ctx.providers.find((provider) => provider.name === 'local-echo' && provider.configured);
  if (local) return { provider: local.name, model: local.defaultModelId ?? 'local-echo-1', local: true };
  const reason = ctx.chatUnavailableReason();
  if (reason) t.requiresRealProvider(reason);
  return { provider: ctx.provider.name, model: ctx.model, local: ctx.offline };
}

/** A transient agent with hooks; a refusal of the host ends the scenario with the message. */
async function hookAgent(t, ctx, target, suffix, hooks, body = {}) {
  try {
    return await ctx.createAgent(suffix, { provider: target.provider, model: target.model, body: { toolNames: [DATETIME], hooks, ...body } });
  } catch (error) {
    if (error instanceof ApiError) t.must(`the host accepts the hooks of the agent ${suffix}`, false, error.message);
    throw error;
  }
}

/** The body of a full update (PUT) of a transient agent. */
const updateBody = (ctx, target, agent, extra) => ({
  name: agent.name, description: agent.description ?? 'Hook validation agent.', systemPrompt: 'You are a precise test assistant. Follow the instructions of the user exactly and answer briefly.',
  chatClientName: target.provider, modelId: target.model, isEnabled: true, toolNames: [DATETIME], knowledgeBases: [], tags: ['lari-demo-tmp'], ...extra
});

const storedHooks = async (ctx, agentId) => (((await ctx.client.get('/api/admin/agents', { expect: 200 })).json ?? []).find((agent) => agent.id === agentId)?.hooks ?? []);

const shape = (hook) => ({ name: hook.name, eventType: hook.eventType, actionType: hook.actionType, target: hook.target, isEnabled: hook.isEnabled, condition: hook.condition ?? null });

/** Runs the agent once and waits for it. */
async function runOnce(t, ctx, agent, input, options = {}) {
  const started = await startRun(ctx.client, { agent: { name: agent.name }, input });
  const done = await waitForRun(ctx.client, started.runId, { timeoutMs: 180_000, ...options });
  t.addRun(started, usageOf(done.events));
  return { started, done, calls: toolCalls(done.events), answer: outputText(done.events, started.runId) };
}

/** The memory audit entries (the witness of a hook that searches memory); ends the scenario as skipped when the host has no memory audit. */
async function readAudit(t, ctx) {
  const response = await ctx.client.get('/api/admin/memory-policy/audit?limit=500');
  if (response.status !== 200 || !Array.isArray(response.json)) t.skip(`the memory audit (the only readable effect of a hook) answered HTTP ${response.status}: this host has no memory service`);
  return response.json;
}

/** Waits for the markers that must appear, then reads the audit once more; returns the number of hits per marker. */
async function hitsOf(t, ctx, markers, expected = []) {
  if (expected.length > 0) await ctx.until(async () => { const entries = await readAudit(t, ctx); return expected.every((marker) => auditHits(entries, marker).length > 0); }, { timeoutMs: 15_000, intervalMs: 1_000 });
  const entries = await readAudit(t, ctx);
  return Object.fromEntries(markers.map((marker) => [marker, auditHits(entries, marker).length]));
}

/** POST an agent that must be refused: returns the response and removes the agent when the host created it after all. */
async function postRefused(ctx, suffix, target, hooks) {
  const name = ctx.tmp(suffix);
  const response = await ctx.client.post('/api/admin/agents', { name, description: 'refused hooks', systemPrompt: 'x', chatClientName: target.provider, modelId: target.model, isEnabled: true, toolNames: [], knowledgeBases: [], tags: ['lari-demo-tmp'], hooks });
  if ([200, 201].includes(response.status) && response.json?.id) await ctx.client.del(`/api/admin/agents/${response.json.id}`);
  return { name, response };
}

const messageOf = (response) => response.json?.message ?? response.text ?? '';

/** A transient managed API tool for the run-time cases: no approval, read only, the echo endpoint (it is never called when the hook is refused). */
async function transientTool(t, ctx, suffix) {
  const name = tmpIdent(suffix);
  const spec = {
    name, description: 'Transient tool of the hooks validation. Takes no arguments.', httpMethod: 'GET', endpointTemplate: `${ECHO_URL}?marker=${name}`,
    headers: {}, parameters: [], isEnabled: true, risk: 'ReadOnly', requiresApproval: false, requiredRoles: [], requiredPermissions: [], timeoutSeconds: 30,
    annotation: 'Calling the transient tool', executionMode: 'Inline'
  };
  const created = await ctx.client.post('/api/admin/integrations/api-tools', spec);
  if (![200, 201].includes(created.status)) t.skip(`an API tool could not be created (HTTP ${created.status}: ${clip(messageOf(created), 160)})`);
  const tool = created.json;
  ctx.defer(`delete API tool ${name}`, () => ctx.client.del(`/api/admin/integrations/api-tools/${tool.id}`));
  return { tool, spec, exposedName: tool.exposedName ?? name };
}

export const scenarios = [
  {
    id: 'hooks.execute-tool',
    title: 'ExecuteTool hooks on RunStarted and ToolCallCompleted: stored, reported as run events in order, fired once per event, the run output unchanged',
    needs: [],
    async run(t, ctx) {
      const target = runTarget(t, ctx);
      await readAudit(t, ctx);
      const started = probeMarker(ctx.stamp, 'run-started');
      const completed = probeMarker(ctx.stamp, 'tool-completed');
      const hooks = [
        probeHook({ name: 'on-run-started', eventType: 'RunStarted', marker: started }),
        probeHook({ name: 'on-tool-completed', eventType: 'ToolCallCompleted', marker: completed })
      ];
      const agent = await hookAgent(t, ctx, target, 'hook-execute', hooks);
      t.addEvidence('agentId', agent.id);
      const stored = await storedHooks(ctx, agent.id);
      t.check('the agent stores both hooks (name, event type, action ExecuteTool, target, enabled)', JSON.stringify(stored.map(shape)) === JSON.stringify(hooks.map((hook) => shape({ ...hook, condition: null }))), stored);
      t.check('the stored arguments are plain values (the unique query)', stored.every((hook, index) => hook.arguments?.query === hooks[index].arguments.query), stored.map((hook) => hook.arguments));

      const { done, calls, answer } = await runOnce(t, ctx, agent, triggerPrompt(target.local));
      t.must('the run completed', done.state === 'Completed', `${done.state}: ${done.terminal?.message ?? ''}`);
      t.check(`the model-side call ${DATETIME} ran once and succeeded`, calls.filter((call) => call.name === DATETIME && call.isError === false).length >= 1, calls.map((call) => `${call.name}:${call.isError}`));
      // A hook's tool call goes through the tool pipeline but is not published as a run event: the trace holds only the call of the loop.
      t.check('the trace holds no tool call for the hook tool (a hook call is not a tool call event)', !calls.some((call) => call.name === 'search_memory'), calls.map((call) => call.name));

      // The hook run events: one started and one completed per hook, in order, with the documented data and no arguments or command text.
      const runs = hookRuns(done.events);
      for (const [hookName, eventType] of [['on-run-started', 'RunStarted'], ['on-tool-completed', 'ToolCallCompleted']]) {
        const run = runs[hookName];
        t.check(`the hook ${hookName} is reported as one HookStarted and one HookCompleted, in that order`, run?.started.length === 1 && run?.ended.length === 1 && run.paired && run.type === 'HookCompleted', run);
        t.check(`the hook ${hookName} event carries the trigger ${eventType}, the action ExecuteTool, the target search_memory, an outcome and a duration`, run?.data?.triggerEventType === eventType && run.data.actionType === 'ExecuteTool' && run.data.target === 'search_memory' && run.data.outcome === 'completed' && typeof run.data.durationMs === 'number' && run.data.durationMs >= 0, run?.data);
      }
      const trigger = done.events.find((event) => event.type === 'RunStarted');
      t.check('the RunStarted hook is reported after the RunStarted event', (runs['on-run-started']?.started[0]?.sequence ?? 0) > (trigger?.sequence ?? Infinity), `${runs['on-run-started']?.started[0]?.sequence} vs ${trigger?.sequence}`);
      t.check('the hook events never carry the hook arguments (the unique query) or an error', !JSON.stringify(Object.values(runs).flatMap((run) => [...run.started, ...run.ended]).map((event) => event.data)).includes(started) && Object.values(runs).every((run) => run.error === undefined), runs);
      t.check('the hook events are not hooks themselves: exactly the two hooks are reported', Object.keys(runs).length === 2, Object.keys(runs));

      // Secondary witness: the tool behind the hook really ran (its memory search is in the audit).
      const hits = await hitsOf(t, ctx, [started, completed], [started, completed]);
      t.check('the RunStarted hook fired (its memory search is in the audit)', hits[started] >= 1, hits);
      t.check('the ToolCallCompleted hook fired (its memory search is in the audit)', hits[completed] >= 1, hits);
      if (target.local) {
        t.check('each hook fired once for its single event', hits[started] === 1 && hits[completed] === 1, hits);
        t.check('the offline answer is the tool result: the hooks did not change the output', /^Local echo: tool get_current_datetime returned /.test(answer), clip(answer, 160));
      }
      t.check('no approval was requested and the run ended on its own', eventsOfType(done.events, 'ApprovalRequested').length === 0, 'ApprovalRequested');
    }
  },
  {
    id: 'hooks.conditions',
    title: 'Hook conditions: a matching condition fires, a non-matching one does not (with a positive control), the grammar is accepted',
    needs: [],
    async run(t, ctx) {
      const target = runTarget(t, ctx);
      await readAudit(t, ctx);
      const marker = (label) => probeMarker(ctx.stamp, `cond-${label}`);
      const agentName = ctx.tmp('hook-conditions');
      const cases = [
        { label: 'match-agent', fires: true, hook: { name: 'agent-and-type', eventType: 'RunStarted', condition: `type == 'RunStarted' and agent == '${agentName}'` } },
        { label: 'other-agent', fires: false, hook: { name: 'other-agent', eventType: 'RunStarted', condition: "agent == 'lari-demo-tmp-hook-somebody-else'" } },
        { label: 'not-other', fires: true, hook: { name: 'not-other-agent', eventType: 'RunStarted', condition: "not (agent == 'lari-demo-tmp-hook-somebody-else')" } },
        { label: 'wrong-type', fires: false, hook: { name: 'wrong-type', eventType: 'RunStarted', condition: "type != 'RunStarted'" } },
        { label: 'message', fires: true, hook: { name: 'message-startswith', eventType: 'RunStarted', condition: "message STARTSWITH 'run started'" } },
        { label: 'tool-match', fires: true, hook: { name: 'tool-datetime', eventType: 'ToolCallCompleted', condition: `tool == '${DATETIME}'` } },
        { label: 'tool-other', fires: false, hook: { name: 'tool-guid', eventType: 'ToolCallCompleted', condition: "tool == 'generate_guid'" } },
        { label: 'tool-or', fires: true, hook: { name: 'tool-or', eventType: 'ToolCallCompleted', condition: "tool == 'generate_guid' or tool contains 'DATE'" } }
      ];
      const hooks = cases.map((entry) => probeHook({ ...entry.hook, marker: marker(entry.label) }));
      const agent = await hookAgent(t, ctx, target, 'hook-conditions', hooks);
      t.check('the conditions are stored as written', JSON.stringify((await storedHooks(ctx, agent.id)).map((hook) => hook.condition)) === JSON.stringify(cases.map((entry) => entry.hook.condition)), cases.length);

      const { done } = await runOnce(t, ctx, agent, triggerPrompt(target.local));
      t.must('the run completed', done.state === 'Completed', `${done.state}: ${done.terminal?.message ?? ''}`);

      // Primary: the hook events. Only a hook whose condition matched is reported at all, so a missing report is a "did not fire".
      const runs = hookRuns(done.events);
      for (const entry of cases.filter((candidate) => candidate.fires)) t.check(`a matching condition is reported (HookStarted and HookCompleted): ${entry.hook.condition}`, runs[entry.hook.name]?.paired === true && runs[entry.hook.name]?.type === 'HookCompleted', runs[entry.hook.name]);
      const reported = cases.filter((entry) => entry.fires).every((entry) => runs[entry.hook.name]?.paired === true);
      for (const entry of cases.filter((candidate) => !candidate.fires)) {
        if (!reported) t.skipCheck(`a non-matching condition is not reported: ${entry.hook.condition}`, 'no positive control: the matching hooks were not reported either, so a missing event proves nothing');
        else t.check(`a non-matching condition is not reported: ${entry.hook.condition}`, runs[entry.hook.name] === undefined, runs[entry.hook.name]);
      }

      // Secondary: the audit witness of the tools behind the hooks.
      const fires = cases.filter((entry) => entry.fires).map((entry) => marker(entry.label));
      const hits = await hitsOf(t, ctx, cases.map((entry) => marker(entry.label)), fires);
      // The positive controls: every hook that must fire is in the audit. Only then does a missing entry of the others mean "did not fire".
      for (const entry of cases.filter((candidate) => candidate.fires)) t.check(`a matching condition fires: ${entry.hook.condition}`, hits[marker(entry.label)] >= 1, hits);
      const controlled = cases.filter((entry) => entry.fires).every((entry) => hits[marker(entry.label)] >= 1);
      for (const entry of cases.filter((candidate) => !candidate.fires)) {
        if (!controlled) t.skipCheck(`a non-matching condition does not fire: ${entry.hook.condition}`, 'no positive control: the matching hooks did not fire either, so a missing entry proves nothing');
        else t.check(`a non-matching condition does not fire: ${entry.hook.condition}`, hits[marker(entry.label)] === 0, hits);
      }

      // The accepted grammar (save only): the documented examples, case-insensitive names, quoting, and the limits.
      const accepted = validConditions();
      const grammar = await ctx.client.post('/api/admin/agents', {
        name: ctx.tmp('hook-grammar'), description: 'grammar', systemPrompt: 'x', chatClientName: target.provider, modelId: target.model, isEnabled: true, toolNames: [], knowledgeBases: [], tags: ['lari-demo-tmp'],
        hooks: accepted.map((entry, index) => hookDef({ name: `g${index}`, eventType: 'RunStarted', target: DATETIME, condition: entry.condition }))
      });
      if (grammar.json?.id) ctx.defer('delete grammar agent', () => ctx.client.del(`/api/admin/agents/${grammar.json.id}`));
      t.check(`the closed grammar is accepted (${accepted.length} conditions: documented examples, upper case, doubled quote, 8 comparisons, 4 nested parentheses)`, grammar.status === 201, `HTTP ${grammar.status} ${clip(messageOf(grammar), 300)}`);
      t.check('a condition is stored trimmed', (grammar.json?.hooks ?? []).every((hook, index) => hook.condition === accepted[index].condition.trim()), (grammar.json?.hooks ?? []).map((hook) => hook.condition));
    }
  },
  {
    id: 'hooks.definition-validation',
    title: 'Hooks refused at definition time (create and update): invalid conditions, unknown tool, tools that need approval, per-chunk events, limits; nothing is stored',
    needs: ['tool:echo-approval', 'tool:echo-background'],
    async run(t, ctx) {
      const target = runTarget(t, ctx);
      const approval = await useFixture(t, ctx, 'tool:echo-approval');
      const background = await useFixture(t, ctx, 'tool:echo-background');
      const keep = [hookDef({ name: 'keep', eventType: 'RunStarted', target: DATETIME })];
      const baseline = await hookAgent(t, ctx, target, 'hook-baseline', keep);
      const before = JSON.stringify((await storedHooks(ctx, baseline.id)).map(shape));
      const names = new Set(((await ctx.client.get('/api/admin/agents', { expect: 200 })).json ?? []).map((agent) => agent.name));
      const base = (extra) => hookDef({ name: 'bad', eventType: 'RunStarted', target: DATETIME, ...extra });

      /** One refusal: the create answers 400 (or the given status), the update of the baseline too, with the message. */
      const refuse = async (label, hooks, { pattern, status = 400 } = {}) => {
        const created = await postRefused(ctx, 'hook-rejected', target, hooks);
        const updated = await ctx.client.put(`/api/admin/agents/${baseline.id}`, updateBody(ctx, target, baseline, { hooks }));
        if (updated.status === 200) await ctx.client.put(`/api/admin/agents/${baseline.id}`, updateBody(ctx, target, baseline, { hooks: keep }));
        t.check(`refused: ${label}`, created.response.status === status && updated.status === status && (!pattern || (pattern.test(messageOf(created.response)) && pattern.test(messageOf(updated)))), `create HTTP ${created.response.status} ${clip(messageOf(created.response), 140)}; update HTTP ${updated.status} ${clip(messageOf(updated), 140)}`);
      };

      for (const entry of invalidConditions()) await refuse(`invalid condition (${entry.label})`, [base({ condition: entry.condition })], { pattern: /condition/i });
      await refuse('a tool that does not exist', [base({ target: 'lari_demo_tmp_no_such_tool' })], { pattern: /does not exist/i });
      await refuse('a tool that requires approval (the approval echo tool)', [base({ target: approval.exposedName })], { pattern: /requires approval/i });
      await refuse('a background tool that requires approval (the background echo tool)', [base({ target: background.exposedName })], { pattern: /requires approval|background/i });
      for (const eventType of PER_DELTA_EVENTS) await refuse(`the per-chunk event ${eventType}`, [base({ eventType })], { pattern: /chunk|cannot be used/i });
      for (const eventType of HOOK_REPORT_EVENTS) await refuse(`the hook report event ${eventType} (a hook must not run on its own reports)`, [base({ eventType })], { pattern: /hook|cannot be used/i });
      await refuse('an unknown event type name', [base({ eventType: 'NoSuchEvent' })]);
      await refuse('a numeric event type (event types are bound by name)', [base({ eventType: 5 })]);
      await refuse('an unknown action type name', [base({ actionType: 'Telepathy' })]);
      await refuse('a hook without a name', [base({ name: ' ' })], { pattern: /name/i });
      await refuse(`a hook name longer than ${HOOK_LIMITS.nameLength} characters`, [base({ name: 'n'.repeat(HOOK_LIMITS.nameLength + 1) })], { pattern: /name/i });
      await refuse('two hooks with the same name (ignoring case)', [base({ name: 'Same' }), base({ name: 'same' })], { pattern: /more than once|unique/i });
      await refuse(`more than ${HOOK_LIMITS.hooksPerAgent} hooks`, manyHooks(HOOK_LIMITS.hooksPerAgent + 1), { pattern: /at most/i });
      await refuse('a hook without a target', [base({ target: '' })], { pattern: /target/i });

      t.check('nothing was stored: the baseline agent keeps exactly its hook after every refused update', JSON.stringify((await storedHooks(ctx, baseline.id)).map(shape)) === before, await storedHooks(ctx, baseline.id));
      const after = new Set(((await ctx.client.get('/api/admin/agents', { expect: 200 })).json ?? []).map((agent) => agent.name));
      t.check('nothing was stored: no agent was created by a refused request', !after.has(ctx.tmp('hook-rejected')) && [...after].filter((name) => !names.has(name)).every((name) => name === baseline.name), [...after].filter((name) => !names.has(name)));
      t.skipCheck('a condition that stopped parsing after the agent was saved fails closed (the hook is skipped, a warning names it, the run is unaffected)', 'unreachable over HTTP: the API refuses such a condition when it is saved, so it needs an agent stored by code; covered by the unit tests of DefaultHookService', 'skipped');
    }
  },
  {
    id: 'hooks.failing-hook',
    title: 'A hook that fails at run time (bad tool arguments, a tool deleted after the save) is skipped: the run, its output and the other hooks are unaffected',
    needs: [],
    async run(t, ctx) {
      const target = runTarget(t, ctx);
      await readAudit(t, ctx);
      const control = probeMarker(ctx.stamp, 'after-failures');
      const gone = await transientTool(t, ctx, 'hook-gone');
      // Saved while the tool exists, valid for the API: arguments that make the tool fail, a schema mismatch (not checked at save), and a tool that is deleted below.
      const hooks = [
        hookDef({ name: 'tool-error', eventType: 'RunStarted', target: 'get_random_number', args: { min: 50, max: 10 } }),
        hookDef({ name: 'schema-mismatch', eventType: 'RunStarted', target: 'get_random_number', args: { min: 'not-a-number' } }),
        hookDef({ name: 'unknown-tool-at-run-time', eventType: 'RunStarted', target: gone.exposedName }),
        probeHook({ name: 'control-after-failures', eventType: 'RunStarted', marker: control })
      ];
      const agent = await hookAgent(t, ctx, target, 'hook-failing', hooks);
      const removed = await ctx.client.del(`/api/admin/integrations/api-tools/${gone.tool.id}`);
      t.check('the tool of the third hook was deleted after the hook was saved (the hook now names an unknown tool)', [200, 204].includes(removed.status), `HTTP ${removed.status} ${clip(messageOf(removed), 160)}`);
      t.check('the agent still stores all four hooks', (await storedHooks(ctx, agent.id)).length === 4, (await storedHooks(ctx, agent.id)).map((hook) => hook.name));

      const { done, calls, answer, started } = await runOnce(t, ctx, agent, triggerPrompt(target.local));
      t.check('the run completed (hook failures never fail the run)', done.state === 'Completed', `${done.state}: ${done.terminal?.message ?? ''}`);
      t.check('the run is not paused and no hook error reached the trace (no failed tool call, no RunFailed)', calls.every((call) => call.isError === false) && eventsOfType(done.events, 'RunFailed').length === 0, calls.map((call) => `${call.name}:${call.isError}`));
      t.check(`the model-side tool ${DATETIME} ran and its result is unchanged`, calls.some((call) => call.name === DATETIME && call.isError === false), calls.map((call) => call.name));
      if (target.local) t.check('the offline answer is the tool result, exactly as without hooks', /^Local echo: tool get_current_datetime returned /.test(answer), clip(answer, 200));
      const hits = await hitsOf(t, ctx, [control], [control]);
      t.check('the hook after the failing ones still ran (a failure skips only that hook)', hits[control] >= 1, hits);
      // The failures are run events now: each failing hook has a HookStarted and a HookFailed with a short error; the log warning stays as the operator's detail.
      const runs = hookRuns(done.events);
      for (const name of ['tool-error', 'schema-mismatch']) {
        t.check(`the failing hook ${name} is reported as HookStarted then HookFailed with an error and the outcome failed`, runs[name]?.paired === true && runs[name]?.type === 'HookFailed' && runs[name]?.outcome === 'failed' && typeof runs[name]?.error === 'string' && runs[name].error.length > 0 && runs[name].error.length <= 200, runs[name]);
      }
      t.check('the hook of the deleted tool is reported once and does not fail the run (an unknown tool does nothing: HookCompleted)', runs['unknown-tool-at-run-time']?.paired === true && runs['unknown-tool-at-run-time']?.type === 'HookCompleted', runs['unknown-tool-at-run-time']);
      t.check('the hook after the failures is reported as completed', runs['control-after-failures']?.paired === true && runs['control-after-failures']?.type === 'HookCompleted', runs['control-after-failures']);
      t.check('the reports keep the order of the hooks (the four hooks started in definition order)', JSON.stringify(Object.values(runs).sort((a, b) => a.started[0].sequence - b.started[0].sequence).map((run) => run.name)) === JSON.stringify(hooks.map((hook) => hook.name)), Object.keys(runs));
      t.check('the run outcome is unchanged by the failures: no RunFailed event', eventsOfType(done.events, 'RunFailed').length === 0, done.state);
      void started;
    }
  },
  {
    id: 'hooks.approval-not-bypassed',
    title: 'A hook tool that needs approval does not bypass it: refused at save, and refused at run time when the tool changed afterwards (no pause, no inbox entry)',
    needs: ['tool:echo-approval'],
    async run(t, ctx) {
      const target = runTarget(t, ctx);
      await readAudit(t, ctx);
      const approval = await useFixture(t, ctx, 'tool:echo-approval');
      const control = probeMarker(ctx.stamp, 'after-approval-tool');
      const refused = await postRefused(ctx, 'hook-approval', target, [hookDef({ name: 'needs-approval', eventType: 'RunStarted', target: approval.exposedName })]);
      t.check('save time: a hook on a tool that requires approval is refused with 400', refused.response.status === 400 && /requires approval/i.test(messageOf(refused.response)), `HTTP ${refused.response.status} ${clip(messageOf(refused.response), 200)}`);

      // Run time: the pipeline reads the live descriptor, so a tool that was changed to require approval after the hook was saved is refused for the hook.
      const tool = await transientTool(t, ctx, 'hook-approval');
      const agent = await hookAgent(t, ctx, target, 'hook-approval', [
        hookDef({ name: 'tool-later-needs-approval', eventType: 'RunStarted', target: tool.exposedName }),
        probeHook({ name: 'control-after-approval-tool', eventType: 'RunStarted', marker: control })
      ]);
      const update = await ctx.client.put(`/api/admin/integrations/api-tools/${tool.tool.id}`, { ...tool.spec, requiresApproval: true });
      t.must('the tool was changed to require approval after the hook was saved', update.status === 200, `HTTP ${update.status} ${clip(messageOf(update), 200)}`);

      const { started, done } = await runOnce(t, ctx, agent, triggerPrompt(target.local));
      t.check('the run was not paused for approval and completed on its own', done.state === 'Completed' && eventsOfType(done.events, 'ApprovalRequested').length === 0, `${done.state}; ApprovalRequested: ${eventsOfType(done.events, 'ApprovalRequested').length}`);
      const pending = (await ctx.client.get('/api/lari/approvals/pending?limit=100', { expect: 200 })).json;
      t.check('the approvals inbox holds no entry for the run (nobody could approve the hook call)', !(pending.items ?? []).some((item) => item.runId === started.runId), pending.total);
      const history = (await ctx.client.get('/api/lari/approvals/history?limit=100', { expect: 200 })).json;
      t.check('the approvals history holds no decision for the run', !(history.items ?? []).some((item) => item.runId === started.runId), history.total);
      t.check('no tool call of the API tool appears in the trace', !toolCalls(done.events).some((call) => call.name === tool.exposedName), toolCalls(done.events).map((call) => call.name));
      const hits = await hitsOf(t, ctx, [control], [control]);
      t.check('the hook after the refused one still ran', hits[control] >= 1, hits);
      const runs = hookRuns(done.events);
      const refusedRun = runs['tool-later-needs-approval'];
      t.check('the refused hook is reported as HookFailed (outcome failed) with an error that names the approval requirement', refusedRun?.paired === true && refusedRun?.type === 'HookFailed' && /approval/i.test(refusedRun?.error ?? ''), refusedRun);
      t.check('the hook after the refused one is reported as completed', runs['control-after-approval-tool']?.type === 'HookCompleted', runs['control-after-approval-tool']);
      t.skipCheck('the API tool was not called at all', 'the echo endpoint is not readable from the harness and the host log is not readable over HTTP; the refusal is seen as the missing pause and the unchanged run', 'skipped');
    }
  },
  {
    id: 'hooks.command-refused',
    title: 'BashCommand and Script hooks with the default (empty) allowlist: refused when saved, nothing stored, the run is unaffected',
    needs: [],
    async run(t, ctx) {
      const target = runTarget(t, ctx);
      const info = await ctx.client.get('/api/admin/hook-commands', { expect: 200 });
      t.check('GET /api/admin/hook-commands answers { allowed, commands } and never command text', typeof info.json?.allowed === 'boolean' && Array.isArray(info.json?.commands) && info.json.commands.every((command) => Object.keys(command).join() === 'id'), info.json);
      if (info.json?.allowed) t.skip(`command hooks are enabled for this tenant (${info.json.commands.length} command ids): the harness does not author command hooks on a host that has a command allowlist`);
      t.check('the default: not allowed and no command ids', info.json.allowed === false && info.json.commands.length === 0, info.json);

      const baseline = await hookAgent(t, ctx, target, 'hook-command-baseline', [hookDef({ name: 'keep', eventType: 'RunStarted', target: DATETIME })]);
      const before = JSON.stringify((await storedHooks(ctx, baseline.id)).map(shape));
      const names = new Set(((await ctx.client.get('/api/admin/agents', { expect: 200 })).json ?? []).map((agent) => agent.name));
      for (const actionType of ['BashCommand', 'Script']) {
        for (const [label, commandTarget] of [['a command id that is not registered', 'lari-demo-tmp-not-registered'], ['shell text instead of an id', 'echo lari-demo-tmp-shell-text']]) {
          const hooks = [hookDef({ name: 'cmd', eventType: 'RunStarted', actionType, target: commandTarget })];
          const created = await postRefused(ctx, 'hook-command', target, hooks);
          const updated = await ctx.client.put(`/api/admin/agents/${baseline.id}`, updateBody(ctx, target, baseline, { hooks }));
          if (updated.status === 200) await ctx.client.put(`/api/admin/agents/${baseline.id}`, updateBody(ctx, target, baseline, { hooks: [hookDef({ name: 'keep', eventType: 'RunStarted', target: DATETIME })] }));
          // 403 for a tenant that is not listed in Runtime:Hooks:CommandHookTenants; 400 would mean the tenant is listed but has no allowlist.
          t.check(`${actionType} with ${label}: refused when created (403, or 400 for a listed tenant without an allowlist) and when updated`, [400, 403].includes(created.response.status) && created.response.status === updated.status, `create HTTP ${created.response.status} ${clip(messageOf(created.response), 120)}; update HTTP ${updated.status}`);
          t.check(`${actionType} with ${label}: the refusal does not echo the command text`, !`${created.response.text}${updated.text}`.includes('shell-text'), clip(created.response.text, 160));
        }
      }
      t.check('nothing was stored: the baseline agent keeps its hook', JSON.stringify((await storedHooks(ctx, baseline.id)).map(shape)) === before, await storedHooks(ctx, baseline.id));
      const after = ((await ctx.client.get('/api/admin/agents', { expect: 200 })).json ?? []).map((agent) => agent.name).filter((name) => !names.has(name));
      t.check('nothing was stored: no agent was created by a refused request', after.length === 0, after);
      const { done } = await runOnce(t, ctx, baseline, triggerPrompt(target.local));
      t.check('the run reports only the stored hook (the refused command hooks never existed): one HookStarted and one HookCompleted', JSON.stringify(Object.keys(hookRuns(done.events))) === JSON.stringify(['keep']) && hookRuns(done.events).keep?.type === 'HookCompleted', Object.keys(hookRuns(done.events)));
      t.check('the run of the agent is unaffected (it completes and the tool ran)', done.state === 'Completed' && toolCalls(done.events).some((call) => call.name === DATETIME && call.isError === false), `${done.state}: ${done.terminal?.message ?? ''}`);
      t.skipCheck('a command hook of a tenant that was removed from Runtime:Hooks:CommandHookTenants is skipped at run time', 'needs a host that lists the tenant and registers a command allowlist, which the harness does not set up', 'skipped');
    }
  }
];
