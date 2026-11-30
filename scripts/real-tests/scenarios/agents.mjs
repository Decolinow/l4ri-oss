// Agents: skills (search and read), the prompt catalog, delegation with nested spans, structured output with a
// negative case, and reasoning settings. The agents are the ones of the base data (the ops assistant, the triage orchestrator, the
// extractor, the analyst), with fixed values to check: the escalation code of the skill, the harness phrase of the prompt, the on-call
// handover code of the delegation child. Model-dependent checks are requires-real-provider with the offline provider.
import { VALUES } from '../fixtures/manifest.mjs';
import { useFixture } from '../lib/fixtures.mjs';
import { camelKeys, eventsOfType, pick, outputText, startRun, toolCalls, usageOf, waitForRun } from '../lib/runs.mjs';
import { clip } from '../lib/util.mjs';

export const suite = 'agents';

async function runAgentOnce(t, ctx, agent, input, timeoutMs = 240_000) {
  const started = await startRun(ctx.client, { agent: { name: agent.name }, input });
  const done = await waitForRun(ctx.client, started.runId, { timeoutMs });
  t.addRun(started, usageOf(done.events));
  return { started, done, calls: toolCalls(done.events), answer: outputText(done.events, started.runId) };
}

const needChat = (t, ctx) => {
  const reason = ctx.chatUnavailableReason();
  if (reason) t.requiresRealProvider(reason);
};

/** The allowed values the host names when it refuses an unknown enum value of an agent field. */
async function allowedValues(ctx, field) {
  const body = { name: ctx.tmp('enum-probe'), description: 'probe', chatClientName: ctx.provider.name, modelId: ctx.model, isEnabled: true, toolNames: [], knowledgeBases: [], tags: [], [field]: 'not-a-value' };
  const response = await ctx.client.post('/api/admin/agents', body);
  const match = /Allowed values: ([^.]+)\./.exec(response.json?.message ?? '');
  return { status: response.status, values: match ? match[1].split(',').map((value) => value.trim()) : [], message: response.json?.message };
}

export const scenarios = [
  {
    id: 'agents.skills',
    title: 'Skills: catalog entry bound to an agent, search_skills then read_skill, activation event',
    needs: ['skill:escalation-protocol', 'agent:ops-assistant'],
    async run(t, ctx) {
      needChat(t, ctx);
      const skill = await useFixture(t, ctx, 'skill:escalation-protocol');
      const key = skill.raw.key;
      t.check('the skill is in the catalog (enabled, with its instructions)', Boolean(skill.raw.key) && skill.raw.isEnabled === true && String(skill.raw.instructions).includes(VALUES.escalationCode), skill.raw);
      t.metric('skillVersion', skill.raw.version);
      const agent = (await useFixture(t, ctx, 'agent:ops-assistant')).raw;
      t.check('the agent stores the skill binding', (agent.skillBindings ?? []).some((binding) => (binding.skillKey ?? binding.key) === key), agent.skillBindings);
      if (ctx.offline) {
        const { calls, done } = await runAgentOnce(t, ctx, agent, 'Find a skill. tool:search_skills');
        t.check('the skill tools are offered to an agent with a skill binding (search_skills is callable)', calls.some((call) => call.name === 'search_skills'), calls.map((call) => call.name));
        t.check('the run completed', done.state === 'Completed', done.state);
        t.skipCheck('search_skills then read_skill, activation and the skill instructions followed', 'needs a real model', 'requires-real-provider');
        return;
      }
      const { done, calls, answer } = await runAgentOnce(t, ctx, agent, 'What is the escalation protocol code? Search your skills first and follow the matching skill.');
      t.check('the run completed', done.state === 'Completed', `${done.state}: ${done.terminal?.message ?? ''}`);
      const names = calls.map((call) => call.name);
      t.check('the agent called search_skills and then read_skill', names.includes('search_skills') && names.includes('read_skill') && names.indexOf('search_skills') < names.indexOf('read_skill'), names);
      t.check('the trace carries a SkillActivated event for the skill', eventsOfType(done.events, 'SkillActivated').some((event) => JSON.stringify(event.data).includes(key)), eventsOfType(done.events, 'SkillActivated').length);
      t.check(`the answer follows the skill instructions (${VALUES.escalationCode})`, answer.includes(VALUES.escalationCode), clip(answer, 200));
    }
  },
  {
    id: 'agents.prompts',
    title: 'Prompt catalog: ${{prompt:key}} in a system prompt is resolved',
    needs: ['prompt:desk-facts', 'agent:ops-assistant'],
    async run(t, ctx) {
      needChat(t, ctx);
      const prompt = await useFixture(t, ctx, 'prompt:desk-facts');
      t.check('the prompt is in the catalog (enabled, with the harness phrase)', Boolean(prompt.raw.key) && prompt.raw.isEnabled === true && String(prompt.raw.content).includes(VALUES.harnessPhrase), prompt.raw);
      const agent = (await useFixture(t, ctx, 'agent:ops-assistant')).raw;
      t.check('the agent holds the prompt placeholder in its system prompt', Boolean(agent.id) && String(agent.systemPrompt).includes(`\${{prompt:${prompt.raw.key}}}`), agent.systemPrompt);
      const { done, answer } = await runAgentOnce(t, ctx, agent, 'What is the secret harness phrase? Reply with the phrase only.');
      t.check('the run completed', done.state === 'Completed', `${done.state}: ${done.terminal?.message ?? ''}`);
      t.realCheck(`the model knows the phrase from the resolved prompt (${VALUES.harnessPhrase})`, answer.includes(VALUES.harnessPhrase), clip(answer, 200));
      // The run trace shows the final response from the completion event: for a short answer it is the streamed text, whole.
      const completion = done.terminal?.data ?? {};
      t.check('RunCompleted carries the final response (data.output equals the streamed answer)', completion.output === answer && completion.outputTruncated === false, `${clip(String(completion.output ?? ''), 120)} | truncated=${completion.outputTruncated}`);
      t.check('the completion event reports the length of the answer', completion.outputCharacters === answer.length, `${completion.outputCharacters} vs ${answer.length}`);
    }
  },
  {
    id: 'agents.delegation',
    title: 'Delegation: delegate_to_<name>, nested spans in the trace, the child answer reaches the parent',
    needs: ['agent:triage', 'agent:ops-assistant'],
    async run(t, ctx) {
      needChat(t, ctx);
      const child = (await useFixture(t, ctx, 'agent:ops-assistant')).raw;
      const parent = (await useFixture(t, ctx, 'agent:triage')).raw;
      t.check('the parent stores the delegation target', (parent.delegationTargetIds ?? []).includes(child.id) && parent.delegationMode === 'Explicit', { ids: parent.delegationTargetIds, mode: parent.delegationMode });
      const toolName = `delegate_to_${child.name}`;
      const input = ctx.offline ? `Ask the specialist. tool:${toolName}` : 'What is the on-call handover code? Ask the operations assistant.';
      const { started, done, calls, answer } = await runAgentOnce(t, ctx, parent, input);
      t.check('the run completed', done.state === 'Completed', `${done.state}: ${done.terminal?.message ?? ''}`);
      const started1 = eventsOfType(done.events, 'DelegationStarted')[0];
      t.check('the parent called the delegate_to_<name> tool (DelegationStarted names it and the child run)', started1?.data?.toolName === toolName && Boolean(started1.data.childRunId), started1?.data ?? done.events.map((event) => event.type).join(','));
      t.check('DelegationCompleted reports the child as Completed without error', eventsOfType(done.events, 'DelegationCompleted').some((event) => event.data?.status === 'Completed' && event.data.isError === false), eventsOfType(done.events, 'DelegationCompleted').map((event) => event.data));
      const nested = done.events.filter((event) => event.sourceRunId && event.sourceRunId !== started.runId);
      t.check('nested spans: events of the child run carry its own run id (sourceRunId) under the root run', nested.length > 0 && nested.every((event) => event.rootRunId === started.runId), `${nested.length} nested events`);
      t.check('nested spans: the child run names its parent run (parentRunId)', nested.some((event) => event.parentRunId === started.runId), nested.slice(0, 2).map((event) => event.parentRunId));
      t.check('the child agent name appears on the nested events', nested.some((event) => event.agentName === child.name), [...new Set(nested.map((event) => event.agentName))]);
      t.realCheck(`the child answer reaches the parent answer (${VALUES.onCallCode})`, answer.includes(VALUES.onCallCode), clip(answer, 200));
      t.check('usage is recorded for both the parent and the child', usageOf(done.events).records >= 2, usageOf(done.events));
    }
  },
  {
    id: 'agents.structured-output',
    title: 'Structured output with ResponseSchema, and a negative case (an invalid schema is refused)',
    needs: ['agent:extractor'],
    async run(t, ctx) {
      needChat(t, ctx);
      const agent = (await useFixture(t, ctx, 'agent:extractor')).raw;
      t.check('the agent stores the response schema', Boolean(agent.responseSchema) && agent.responseSchema.name === 'person', agent.responseSchema);
      const { done, answer } = await runAgentOnce(t, ctx, agent, `Text: "${VALUES.extractedName} turned ${VALUES.extractedAge} last week." Extract the person.`);
      if (ctx.offline) {
        // The offline provider echoes text: the runtime refuses an answer that is not JSON of the schema, with a clear message.
        t.check('an answer that does not follow the schema fails the run with a clear message (negative case)', done.state === 'Failed' && /response schema/i.test(done.terminal?.message ?? ''), `${done.state}: ${done.terminal?.message ?? ''}`);
        t.skipCheck('the answer is JSON that satisfies the schema', 'the offline provider echoes text', 'requires-real-provider');
      } else {
        t.check('the run completed', done.state === 'Completed', `${done.state}: ${done.terminal?.message ?? ''}`);
        let parsed = null;
        try {
          parsed = JSON.parse(answer.trim().replace(/^```(?:json)?|```$/g, ''));
        } catch {
          parsed = null;
        }
        t.check('the answer is valid JSON', parsed !== null, clip(answer, 200));
        t.check('the JSON satisfies the schema: name is a string, age is an integer, no extra keys', parsed && typeof parsed.name === 'string' && Number.isInteger(parsed.age) && Object.keys(parsed).length === 2, parsed);
        t.check(`the values are the right ones (${VALUES.extractedName}, ${VALUES.extractedAge})`, parsed?.name?.includes(VALUES.extractedName.split(' ')[0]) && parsed?.age === VALUES.extractedAge, parsed);
      }
      // Negative: a schema the host cannot use is refused when the agent is saved, with a message, and nothing is created.
      const before = (await ctx.client.get('/api/admin/agents', { expect: 200 })).json.length;
      const bad = await ctx.client.post('/api/admin/agents', { name: ctx.tmp('structured-bad'), description: 'bad schema', systemPrompt: 'x', chatClientName: ctx.provider.name, modelId: ctx.model, isEnabled: true, toolNames: [], knowledgeBases: [], tags: [], responseSchema: { name: 'bad name!', schema: { type: 'array' }, strict: true } });
      t.check('negative: an invalid response schema is refused with HTTP 400 and a message', bad.status === 400 && Boolean(bad.json?.message), `HTTP ${bad.status} ${bad.text.slice(0, 200)}`);
      const after = (await ctx.client.get('/api/admin/agents', { expect: 200 })).json.length;
      t.check('negative: no agent was created by the refused request', after === before, `${before} -> ${after}`);
      t.metric('invalidSchemaMessage', bad.json?.message);
    }
  },
  {
    id: 'agents.reasoning',
    title: 'Reasoning effort and output (where the model supports them)',
    needs: ['agent:analyst'],
    async run(t, ctx) {
      needChat(t, ctx);
      const efforts = await allowedValues(ctx, 'reasoningEffort');
      t.check('the host names the allowed reasoning effort values when one is unknown', efforts.status === 400 && efforts.values.length > 0, efforts.message);
      if (ctx.offline) t.skipCheck('a reasoning model streams reasoning', 'the offline provider has no reasoning', 'requires-real-provider');
      const models = (await ctx.client.get(`/api/admin/modules/${ctx.provider.name}/model-options`)).json?.models ?? [];
      const meta = (await ctx.client.get('/api/admin/agent-providers', { expect: 200 })).json.find((entry) => entry.name === ctx.provider.displayName)?.models?.find((model) => model.id === ctx.model);
      const supported = meta?.supportedParameters ?? [];
      t.metric('modelSupportedParameters', supported);
      t.metric('modelCatalogSize', models.length);
      const high = efforts.values.find((value) => /^high$/i.test(value)) ?? efforts.values.at(-1);
      const low = efforts.values.find((value) => /^(low|minimal)$/i.test(value)) ?? efforts.values[0];
      const outputs = await allowedValues(ctx, 'reasoningOutput');
      const output = outputs.values.find((value) => /summary|full|visible|include/i.test(value)) ?? outputs.values.find((value) => !/^(none|off|hidden)$/i.test(value));
      // The analyst of the base data carries a high reasoning effort; the output option is only probed (the analyst stays as registered).
      const agent = (await useFixture(t, ctx, 'agent:analyst')).raw;
      t.check(`the agent stores reasoningEffort=${high}${output ? ` (reasoningOutput ${output} is accepted by the host)` : ''}`, String(agent.reasoningEffort).toLowerCase() === String(high).toLowerCase(), { effort: agent.reasoningEffort, output: agent.reasoningOutput });
      if (ctx.offline) return;
      const { done, answer } = await runAgentOnce(t, ctx, agent, 'A train leaves at 9:40 in the morning (24-hour clock: 09:40) and the trip takes 2 hours 35 minutes. How many minutes after midnight does it arrive? Think it through.');
      t.check('the run with reasoning effort completed', done.state === 'Completed', `${done.state}: ${done.terminal?.message ?? ''}`);
      t.check('the answer is right (735 minutes after midnight, 12:15)', /735|12:15/.test(answer), clip(answer, 200));
      const reasoningEvents = eventsOfType(done.events, 'ReasoningDeltaProduced').length;
      const usage = camelKeys(pick(eventsOfType(done.events, 'UsageRecorded')[0]?.data, 'tokens'));
      t.metric('reasoning', { events: reasoningEvents, reasoningTokens: usage.reasoningTokens ?? 0, effort: high });
      const reasons = supported.some((name) => /reasoning|thinking|effort/i.test(name)) || reasoningEvents > 0 || (usage.reasoningTokens ?? 0) > 0;
      if (reasons) {
        t.check('a reasoning-capable model reports reasoning (events or reasoning tokens)', reasoningEvents > 0 || (usage.reasoningTokens ?? 0) > 0, { reasoningEvents, usage });
      } else t.skipCheck('a reasoning-capable model reports reasoning', `the model ${ctx.model} does not declare reasoning support; pick one with --model to exercise it`);
      void low;
    }
  }
];
