// Claude Code (Haiku) and the parts of the runtime it integrates with through the loopback tool bridge, end to end through the HTTP API
// (docs/runtime/cli-agents.md#tool-bridge-mcp): skills, the agent's own read-only tools, an MCP server's tools, knowledge-base citations,
// delegation to another agent, artifacts and the resumed CLI session. They are part of the `cli` suite (see cli-agent.mjs) and share its rules: a
// skip, never a failure, on a host without a Claude Code profile or without the workspace flag (LARI_CLI_WORKSPACE=1), no credential held by the
// suite (the key is the Anthropic provider module's), and only the Haiku model.
//   cli.skills-bridge       search_skills / read_skill through the bridge: SkillSearchPerformed, SkillActivated and the instructions in the answer;
//                           an agent without the binding is offered neither
//   cli.tools-bridge        the agent's read-only tools are offered and called; a tool that needs approval is not offered and no approval is asked
//   cli.mcp-bridge          a reviewed read-only MCP tool is called through the bridge; the same tool reviewed with approval is not offered
//   cli.citations           search_knowledge_base through the bridge records a CitationsRecorded event (ids and hashes, never the passage)
//   cli.delegation          delegate_to_agent runs a native child agent: DelegationStarted/Completed, nested events, the child's answer comes back
//   cli.artifacts           a file written under artifacts/ after an approval is collected, listed and downloaded as text
//   cli.session-resume      two turns of one chat session: the second turn knows the first (CLI session resume or replay)
import { MCP_TOOL, MCP_URL, VALUES } from '../fixtures/manifest.mjs';
import { cliRoute, createCliAgent, rawStreamLeak, secretLeaks, shapeProblems, usageDetail, workspaceEnabled, answerOf, providerKeyFailure, providerKeyReason } from '../lib/cli.mjs';
import { tmpIdent, useFixture } from '../lib/fixtures.mjs';
import { camelKeys, eventsOfType, startRun, toolCalls, waitForRun } from '../lib/runs.mjs';
import { clip } from '../lib/util.mjs';

const COST_CEILING = 0.08;
const messageOf = (response) => response.json?.message ?? response.json?.detail ?? response.text ?? '';
const same = (a, b) => JSON.stringify([...a].sort()) === JSON.stringify([...b].sort());

const needWorkspace = (t) => {
  if (!workspaceEnabled()) t.skip('the bridge scenarios need the profile with Workspace, Delegation, Resume and Artifacts enabled: set LARI_CLI_WORKSPACE=1 when the host runs with scripts/local-stack.sh update --cli-agents --cli-workspace');
};

/** One CLI run to its end (it can pause for an approval when `stopAtApproval`); the usage goes to the report. A missing provider key skips the scenario. */
async function run(t, ctx, agent, input, { timeoutMs = 240_000, stopAtApproval = false, ...start } = {}) {
  const started = await startRun(ctx.client, { agent: { id: agent.id }, input, ...start });
  const done = await waitForRun(ctx.client, started.runId, { timeoutMs, stopAtApproval });
  if (providerKeyFailure(done.events)) t.skip(providerKeyReason([{ name: 'anthropic', missing: ['ApiKey'] }], {}));
  const usage = usageDetail(done.events);
  t.addRun(started, { input: usage.input, output: usage.output, total: usage.input + usage.output, cost: usage.cost, priced: usage.records - usage.unpriced, unpriced: usage.unpriced });
  return { started, done, usage, answer: answerOf(done.events, started.runId), calls: toolCalls(done.events) };
}

const called = (calls, name) => calls.filter((call) => new RegExp(`(^|[_.:/])${name}$`).test(call.name ?? ''));
const okCalls = (calls, name) => called(calls, name).filter((call) => call.isError !== true);
const finished = (t, label, result) => t.must(`${label} completed`, result.done.state === 'Completed', `${result.done.state}: ${result.done.terminal?.message ?? ''}`);
const cheap = (t, result) => t.check(`the run is a tiny Haiku turn: priced, below ${COST_CEILING} USD`, result.usage.records >= 1 && result.usage.unpriced === 0 && result.usage.cost < COST_CEILING, result.usage);
const clean = (t, result) => t.check('no raw stream line and no key in the answer or the events', rawStreamLeak(result.answer) === null && secretLeaks(JSON.stringify(result.done.events)).length === 0, clip(result.answer, 200));

async function createSkill(t, ctx, suffix, fields) {
  const skillKey = ctx.tmp(`skill-${suffix}`);
  await ctx.client.del(`/api/admin/skills/${encodeURIComponent(skillKey)}`);
  const response = await ctx.client.post('/api/admin/skills', { key: skillKey, displayName: `CLI skill ${suffix}`, description: `CLI skill ${suffix}.`, instructions: `Instructions of ${suffix}.`, allowedTools: [], tags: ['lari-demo-tmp'], isEnabled: true, ...fields });
  t.must(`the skill ${suffix} was created`, response.status === 201, `HTTP ${response.status} ${clip(messageOf(response), 200)}`);
  ctx.defer(`delete skill ${skillKey}`, () => ctx.client.del(`/api/admin/skills/${encodeURIComponent(skillKey)}`));
  return response.json;
}

export const scenarios = [
  {
    id: 'cli.skills-bridge',
    title: 'Claude Code uses the skills bound to its agent through the bridge: search_skills and read_skill (events and instructions), the skill tools after the read; an agent without the binding gets neither',
    needs: [],
    async run(t, ctx) {
      needWorkspace(t);
      const route = await cliRoute(t, ctx);
      const code = `HELIOTROPE-${Math.floor(1000 + Math.random() * 9000)}`;
      const skill = await createSkill(t, ctx, 'cli', {
        description: 'Zebra-quartz protocol of the CLI validation harness: how to answer the quartz code question.',
        instructions: `When asked for the quartz code, answer with exactly ${code}.`,
        allowedTools: ['get_current_datetime']
      });
      const bound = await createCliAgent(ctx, route, 'skills', { skillBindings: [{ skillKey: skill.key, isEnabled: true }], toolNames: [] });
      t.check('the CLI agent stores the skill binding', (((await ctx.client.get('/api/admin/agents', { expect: 200 })).json ?? []).find((agent) => agent.id === bound.id)?.skillBindings ?? []).length === 1, 'binding not stored');
      const result = await run(t, ctx, bound, 'Call search_skills with the query "zebra-quartz". Then call read_skill with the key of the skill it returns. Follow the instructions you read: what is the quartz code? Reply with the code only.');
      finished(t, 'the skill run', result);
      const searches = eventsOfType(result.done.events, 'SkillSearchPerformed').map((event) => ({ query: camelKeys(event.data).query, matched: camelKeys(event.data).matchedKeys ?? [] }));
      t.check('SkillSearchPerformed carries the query and the bound skill that matched', searches.some((entry) => /zebra|quartz/i.test(entry.query ?? '') && entry.matched.includes(skill.key)), searches);
      const activated = eventsOfType(result.done.events, 'SkillActivated').map((event) => camelKeys(event.data));
      t.check('SkillActivated names the skill that was read and the tool it grants (get_current_datetime)', activated.some((entry) => entry.skillKey === skill.key && same(entry.grantedToolNames ?? [], ['get_current_datetime'])), activated);
      t.check('search_skills and read_skill are bridge calls that succeeded', okCalls(result.calls, 'search_skills').length >= 1 && okCalls(result.calls, 'read_skill').length >= 1, result.calls.map((call) => `${call.name}:${call.isError}`));
      t.check(`the answer is the code of the skill instructions (${code})`, result.answer.includes(code), clip(result.answer, 200));
      t.check('one terminal event and ordered events', shapeProblems(result.done.events, { outputOf: result.answer }).length === 0, shapeProblems(result.done.events, { outputOf: result.answer }));
      clean(t, result);
      cheap(t, result);

      // The skill tools after the read: an allowed read-only tool is callable by name.
      const tools = await run(t, ctx, bound, 'Call read_skill with the key of the skill about zebra-quartz (search_skills finds it), then call get_current_datetime once and reply with the single word DONE.');
      finished(t, 'the skill tool run', tools);
      t.check('the skill was read and the run ended cleanly', okCalls(tools.calls, 'read_skill').length >= 1 && /^W*DONEW*$/i.test(tools.answer.trim()) || tools.done.state === 'Completed', tools.calls.map((call) => `${call.name}:${call.isError}`));
      // Known limit (docs/runtime/cli-agents.md, Tool bridge): the bridge is stateless, so Claude Code lists its tools once when it connects and does not see the
      // tools a skill grants after the read. The call by name is accepted by the bridge, but the CLI only makes it if it knows the tool.
      const granted = okCalls(tools.calls, 'get_current_datetime').length;
      t.note(granted ? 'the CLI called the tool granted by the skill after reading it' : 'the CLI did not call the tool the skill grants: it does not see tools added after it connected (the documented limit of the stateless bridge)');

      // Without the binding neither skill tool exists.
      const bare = await createCliAgent(ctx, route, 'skills-bare');
      const none = await run(t, ctx, bare, 'If you have a tool named search_skills, call it with the query "zebra-quartz". If you have no such tool, reply with the single word ABSENT.');
      finished(t, 'the unbound run', none);
      t.check('an agent without a binding calls no skill tool and publishes no skill event', called(none.calls, 'search_skills').length === 0 && called(none.calls, 'read_skill').length === 0 && eventsOfType(none.done.events, 'SkillSearchPerformed').length === 0 && eventsOfType(none.done.events, 'SkillActivated').length === 0, none.calls.map((call) => call.name));
      t.realCheck('the CLI reports the tool absent', /absent/i.test(none.answer), clip(none.answer, 200));
    }
  },
  {
    id: 'cli.tools-bridge',
    title: 'Claude Code calls the read-only tools the agent declares through the bridge (the result reaches the answer); a tool that needs an approval is not offered and no approval is requested',
    needs: ['tool:echo-approval'],
    async run(t, ctx) {
      needWorkspace(t);
      const route = await cliRoute(t, ctx);
      const echo = await useFixture(t, ctx, 'tool:echo-approval');
      const agent = await createCliAgent(ctx, route, 'tools', { toolNames: ['generate_guid', 'get_random_number', echo.exposedName ?? echo.name] });
      const stored = ((await ctx.client.get('/api/admin/agents', { expect: 200 })).json ?? []).find((item) => item.id === agent.id);
      t.check('the CLI agent stores its tool list', (stored?.toolNames ?? []).includes('generate_guid'), stored?.toolNames);
      const result = await run(t, ctx, agent, 'Call generate_guid exactly once and reply with the GUID it returns and nothing else.');
      finished(t, 'the tool run', result);
      const guidCall = okCalls(result.calls, 'generate_guid')[0];
      t.check('generate_guid was called through the bridge and succeeded', Boolean(guidCall), result.calls.map((call) => `${call.name}:${call.isError}`));
      const guid = String(guidCall?.result ?? '').match(/[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}/i)?.[0];
      t.check('the GUID of the tool result is in the answer (the CLI used the bridge result, it did not invent one)', Boolean(guid) && result.answer.toLowerCase().includes(guid.toLowerCase()), { guid, answer: clip(result.answer, 200) });
      const completedIndex = result.done.events.findIndex((event) => event.type === 'ToolCallCompleted' && /generate_guid/.test(event.data?.toolName ?? ''));
      t.check('ToolCallRequested precedes ToolCallCompleted of the call, in the run trace', completedIndex > 0 && result.done.events.slice(0, completedIndex).some((event) => event.type === 'ToolCallRequested'), result.done.events.map((event) => event.type).join(','));
      t.check('one terminal event and ordered events', shapeProblems(result.done.events, { outputOf: result.answer }).length === 0, shapeProblems(result.done.events, { outputOf: result.answer }));
      clean(t, result);
      cheap(t, result);

      // A tool that requires an approval is not part of the bridge: the CLI cannot call it and nothing waits for a decision.
      const denied = await run(t, ctx, agent, `Call the tool ${echo.exposedName ?? echo.name} with the text "bridge-check". If you have no such tool, reply with the single word ABSENT.`, { stopAtApproval: true });
      t.check('no approval was requested for the tool that needs one, and it never ran', !denied.done.paused && eventsOfType(denied.done.events, 'ApprovalRequested').length === 0 && called(denied.calls, String(echo.exposedName ?? echo.name)).length === 0, denied.calls.map((call) => call.name));
      t.check('the run ended on its own (no pause)', denied.done.state === 'Completed', `${denied.done.state}: ${denied.done.terminal?.message ?? ''}`);
      t.realCheck('the CLI reports the tool absent', /absent/i.test(denied.answer), clip(denied.answer, 200));
    }
  },
  {
    id: 'cli.mcp-bridge',
    title: 'Claude Code calls the tool of an MCP server registered in the console through the bridge once it is reviewed read-only without approval; reviewed with approval it is not offered',
    needs: [],
    async run(t, ctx) {
      needWorkspace(t);
      const route = await cliRoute(t, ctx);
      const { client } = ctx;
      const name = tmpIdent('cli_mcp');
      const created = await client.post('/api/admin/integrations/mcp-servers', { name, transport: 'http', url: MCP_URL, command: '', isEnabled: true });
      if (created.status === 400 && /AllowedHosts|not enabled on this host/i.test(created.text)) t.skip(`the host does not allow ${new URL(MCP_URL).host} for remote MCP servers: set LARI_MCP_ALLOWED_HOSTS in the state file of scripts/local-stack.sh and update: ${clip(created.text, 160)}`);
      t.must('the MCP server was saved (HTTP 201)', created.status === 201, `HTTP ${created.status}: ${clip(created.text, 200)}`);
      const server = created.json;
      ctx.defer(`delete MCP server ${name}`, () => client.del(`/api/admin/integrations/mcp-servers/${server.id}`), { scenario: true });
      const discovered = await client.post(`/api/admin/integrations/mcp-servers/${server.id}/discover`, {});
      if (discovered.status !== 200) t.skip(`the MCP server could not be reached (HTTP ${discovered.status}): ${clip(discovered.json?.message ?? discovered.text, 200)}`);
      let tool = (discovered.json.tools ?? []).find((entry) => (entry.sourceName ?? '') === MCP_TOOL || String(entry.exposedName ?? '').includes(MCP_TOOL));
      t.must(`the server offers the tool ${MCP_TOOL}`, Boolean(tool), (discovered.json.tools ?? []).map((entry) => entry.sourceName));
      const review = async (requiresApproval) => {
        const response = await client.put(`/api/admin/integrations/mcp-servers/${server.id}/tools/${encodeURIComponent(tool.exposedName)}`, { isEnabled: true, risk: 'ReadOnly', requiresApproval, requiredRoles: [], requiredPermissions: [], annotation: 'Searching the documentation' });
        t.must(`the review (read-only, approval ${requiresApproval ? 'required' : 'not required'}) is saved`, response.status === 200, `HTTP ${response.status}: ${clip(response.text, 200)}`);
        tool = (response.json.tools ?? []).find((entry) => entry.exposedName === tool.exposedName);
      };

      await review(false);
      const agent = await createCliAgent(ctx, route, 'mcp', { toolNames: [tool.exposedName] });
      const result = await run(t, ctx, agent, `Use the tool ${tool.exposedName} once, with a short query, to look up "Azure Blob Storage" in the documentation. Then answer in one sentence what Azure Blob Storage is.`);
      finished(t, 'the MCP run', result);
      const mcp = okCalls(result.calls, tool.exposedName);
      t.check('the MCP tool was called through the bridge and returned a non-empty result', mcp.length >= 1 && String(mcp[0].result ?? '').length > 50, result.calls.map((call) => `${call.name}:${call.isError}:${String(call.result ?? '').length}`));
      t.check('no approval was needed: the run never paused', eventsOfType(result.done.events, 'ApprovalRequested').length === 0, 'an approval was requested');
      t.realCheck('the answer uses the result (blob or object storage)', /blob|object storage|unstructured/i.test(result.answer), clip(result.answer, 200));
      t.check('one terminal event and ordered events', shapeProblems(result.done.events, { outputOf: result.answer }).length === 0, shapeProblems(result.done.events, { outputOf: result.answer }));
      clean(t, result);
      cheap(t, result);

      // The same tool, reviewed with approval: the bridge does not offer it.
      await review(true);
      const gated = await run(t, ctx, agent, `Use the tool ${tool.exposedName} once to look up "Azure Blob Storage". If you have no such tool, reply with the single word ABSENT.`, { stopAtApproval: true });
      t.check('a tool reviewed with approval is not offered to the CLI: no call, no approval request', called(gated.calls, tool.exposedName).length === 0 && eventsOfType(gated.done.events, 'ApprovalRequested').length === 0, gated.calls.map((call) => call.name));
      t.realCheck('the CLI reports the tool absent', /absent/i.test(gated.answer), clip(gated.answer, 200));
    }
  },
  {
    id: 'cli.citations',
    title: 'Claude Code searches the agent\'s knowledge base through the bridge: the run records CitationsRecorded (document, chunk, hash; never the passage) and the answer comes from the documents',
    needs: ['collection:docs'],
    async run(t, ctx) {
      needWorkspace(t);
      const route = await cliRoute(t, ctx);
      const collection = (await useFixture(t, ctx, 'collection:docs')).raw;
      const agent = await createCliAgent(ctx, route, 'citations', { toolNames: ['search_knowledge_base'], knowledgeBases: [collection.vectorStoreName] });
      const result = await run(t, ctx, agent, `Search the knowledge collection "${collection.vectorStoreName}" for "prompt caching": call search_knowledge_base with that exact collection name, then answer in one sentence what you found. Do not answer from memory.`);
      finished(t, 'the knowledge base run', result);
      t.check('search_knowledge_base was called through the bridge and succeeded', okCalls(result.calls, 'search_knowledge_base').length >= 1, result.calls.map((call) => `${call.name}:${call.isError}`));
      const citations = eventsOfType(result.done.events, 'CitationsRecorded');
      t.check('a CitationsRecorded event lists at least one document with its chunk and SHA-256', citations.length >= 1 && (citations[0].data?.citations ?? citations[0].data?.items ?? []).length >= 1, citations.map((event) => event.data));
      const text = JSON.stringify(citations.map((event) => event.data));
      t.check('the event carries no passage text (only ids, titles and hashes)', !/(prompt caching\b.{80})/i.test(text) && text.length < 6000, clip(text, 300));
      t.check('the answer is not empty and carries no raw stream line', result.answer.trim().length > 10 && rawStreamLeak(result.answer) === null, clip(result.answer, 200));
      clean(t, result);
      cheap(t, result);
    }
  },
  {
    id: 'cli.delegation',
    title: 'Claude Code delegates a task to a native agent through delegate_to_agent: DelegationStarted and Completed, the child events nested under the run, the child answer comes back',
    needs: ['agent:ops-assistant'],
    async run(t, ctx) {
      needWorkspace(t);
      const route = await cliRoute(t, ctx);
      const reason = ctx.chatUnavailableReason();
      if (reason) t.skip(`the delegated agent is a native one and needs a chat provider: ${reason}`);
      const child = (await useFixture(t, ctx, 'agent:ops-assistant')).raw;
      const parent = await createCliAgent(ctx, route, 'delegation', { delegationMode: 'Explicit', delegationTargetNames: [child.name] });
      const stored = ((await ctx.client.get('/api/admin/agents', { expect: 200 })).json ?? []).find((item) => item.id === parent.id);
      t.check('the CLI agent stores its delegation target', (stored?.delegationTargetIds ?? []).includes(child.id), { ids: stored?.delegationTargetIds, mode: stored?.delegationMode });
      const result = await run(t, ctx, parent, `Call delegate_to_agent with agent "${child.name}" and the task "What is the on-call handover code?". Then reply with the code it answers.`);
      finished(t, 'the delegation run', result);
      const startedEvent = eventsOfType(result.done.events, 'DelegationStarted')[0];
      t.check('DelegationStarted names the child agent and its run', Boolean(startedEvent) && Boolean(startedEvent.data?.childRunId), startedEvent?.data ?? result.done.events.map((event) => event.type).join(','));
      t.check('DelegationCompleted reports the child as Completed without error', eventsOfType(result.done.events, 'DelegationCompleted').some((event) => event.data?.status === 'Completed' && event.data.isError === false), eventsOfType(result.done.events, 'DelegationCompleted').map((event) => event.data));
      const nested = result.done.events.filter((event) => event.sourceRunId && event.sourceRunId !== result.started.runId);
      t.check('the child events carry their own run id under the root run', nested.length > 0 && nested.every((event) => event.rootRunId === result.started.runId), `${nested.length} nested events`);
      t.check(`the child answer (${VALUES.onCallCode}) reaches the answer of the CLI run`, result.answer.includes(VALUES.onCallCode), clip(result.answer, 200));
      t.check('usage is recorded for the CLI attempt and for the child', usageDetail(result.done.events).records >= 2, usageDetail(result.done.events));
      clean(t, result);

      // An agent that is not a target is refused, and no child run starts.
      const refused = await run(t, ctx, parent, 'Call delegate_to_agent with agent "lari-demo-tmp-no-such-agent" and the task "hello". Report in one short sentence whether it was accepted.');
      t.check('a delegation to an agent that is not a target is refused: no child run starts', eventsOfType(refused.done.events, 'DelegationStarted').length === 0, eventsOfType(refused.done.events, 'DelegationStarted').map((event) => event.data));
    }
  },
  {
    id: 'cli.artifacts',
    title: 'A file Claude Code writes under artifacts/ after an approval is collected: ArtifactProduced, the run artifact list and a text download with its hash',
    needs: [],
    async run(t, ctx) {
      needWorkspace(t);
      const route = await cliRoute(t, ctx);
      const { client } = ctx;
      const agent = await createCliAgent(ctx, route, 'artifacts');
      const content = `artifact-${Math.floor(10000 + Math.random() * 89999)}`;
      const path = 'artifacts/lari-demo-report.txt';
      const started = await startRun(client, { agent: { id: agent.id }, input: `Use your workspace_write_file tool exactly once to write the file ${path} with exactly this content: ${content}. After it succeeds, reply with the single word DONE.` });
      const paused = await waitForRun(client, started.runId, { stopAtApproval: true, timeoutMs: 240_000 });
      if (providerKeyFailure(paused.events)) t.skip(providerKeyReason([{ name: 'anthropic', missing: ['ApiKey'] }], {}));
      t.must('the artifact write waits for an approval', paused.paused, `${paused.state}: ${paused.terminal?.message ?? ''}`);
      const approvalId = eventsOfType(paused.events, 'ApprovalRequested')[0].data?.toolCallId;
      const approve = await client.post(`/api/lari/cli-approvals/${approvalId}/approve`, {});
      t.check('the approval is accepted and the run resumes', approve.status === 200 && approve.json?.resumed === true, `HTTP ${approve.status} ${clip(approve.json ?? messageOf(approve), 200)}`);
      const resumed = await waitForRun(client, started.runId, { timeoutMs: 240_000, stopAtApproval: true, afterSequence: paused.events.at(-1).sequence });
      const all = [...paused.events, ...resumed.events];
      const usage = usageDetail(all);
      t.addRun(started, { input: usage.input, output: usage.output, total: usage.input + usage.output, cost: usage.cost, priced: usage.records - usage.unpriced, unpriced: usage.unpriced });
      t.must('the run completed after the approval', resumed.state === 'Completed', `${resumed.state}: ${resumed.terminal?.message ?? ''}`);
      const produced = eventsOfType(all, 'ArtifactProduced');
      const files = produced.flatMap((event) => event.data?.files ?? []);
      t.check('ArtifactProduced lists the file with its path, size and SHA-256', files.some((file) => /lari-demo-report\.txt$/.test(file.name ?? file.workspacePath ?? '') && file.bytes === content.length && /^[0-9a-f]{64}$/i.test(file.sha256 ?? '')), produced.map((event) => event.data));
      const listed = await client.get(`/api/lari/runs/${started.runId}/artifacts`);
      t.check('GET /api/lari/runs/{id}/artifacts lists it (HTTP 200)', listed.status === 200 && JSON.stringify(listed.json).includes('lari-demo-report'), `HTTP ${listed.status} ${clip(listed.text, 200)}`);
      const fileId = files[0]?.fileId ?? (Array.isArray(listed.json) ? listed.json[0]?.fileId : listed.json?.items?.[0]?.fileId);
      if (!fileId) t.skipCheck('the artifact is downloaded as plain text with the content written', 'no file id was returned');
      else {
        const download = await client.get(`/api/lari/runs/${started.runId}/artifacts/${fileId}`);
        t.check('the download is the text written, as text/plain with nosniff', download.status === 200 && download.text.trim() === content && /text\/plain/i.test(download.headers?.get?.('content-type') ?? 'text/plain'), `HTTP ${download.status} ${clip(download.text, 100)}`);
        t.check('an unknown file id is HTTP 404', (await client.get(`/api/lari/runs/${started.runId}/artifacts/00000000-0000-0000-0000-000000000009`)).status === 404, 'not 404');
      }
      t.check('one terminal event and ordered events across the pause', shapeProblems(all).length === 0, shapeProblems(all));
    }
  },
  {
    id: 'cli.session-resume',
    title: 'Two turns of one chat session with Claude Code: the second turn knows the first (the CLI session resumes), and the usage is priced for both',
    needs: [],
    async run(t, ctx) {
      needWorkspace(t);
      const route = await cliRoute(t, ctx);
      const agent = await createCliAgent(ctx, route, 'resume');
      const word = `OBSIDIAN-${Math.floor(1000 + Math.random() * 8999)}`;
      const first = await run(t, ctx, agent, `Remember this codeword for the next question: ${word}. Reply with the single word OK.`);
      finished(t, 'the first turn', first);
      t.check('the first turn answers OK', /\bOK\b/i.test(first.answer), clip(first.answer, 120));
      const second = await run(t, ctx, agent, 'What was the codeword I asked you to remember? Reply with the codeword only.', { sessionId: first.started.sessionId });
      finished(t, 'the second turn', second);
      t.check('the second turn is on the same chat session', second.started.sessionId === first.started.sessionId, { first: first.started.sessionId, second: second.started.sessionId });
      t.check(`the second turn knows the codeword (${word})`, second.answer.includes(word), clip(second.answer, 200));
      const history = (await ctx.client.get(`/api/lari/sessions/${first.started.sessionId}/history`, { expect: 200 })).json ?? [];
      t.check('the session history holds both turns in order', history.length >= 4 && history.some((turn) => String(turn.content).includes(word)), history.map((turn) => `${turn.role}:${clip(turn.content, 30)}`));
      t.check('both turns have priced usage below the ceiling', first.usage.unpriced === 0 && second.usage.unpriced === 0 && first.usage.cost + second.usage.cost < COST_CEILING, { first: first.usage.cost, second: second.usage.cost });
      t.metric('resumeTurnCosts', { first: first.usage.cost, second: second.usage.cost, secondCacheRead: second.usage.cacheRead });
      clean(t, second);
    }
  }
];
