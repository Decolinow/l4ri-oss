// Skills loaded in the MIDDLE of a conversation (docs/skills/prompt-caching.md). The scenarios of this file are registered by skills.mjs
// (suite `skills`); they need a real model, so with the offline provider they end as requires-real-provider.
//
//   skills.mid-conversation-tools     turn 1 needs no skill; turn 2 asks for something only a skill-granted tool can answer (search_skills,
//                                     read_skill, then generate_guid, which the agent does not have before read_skill); turn 3 of the same
//                                     session needs the tool again. A skill read with read_skill stays active for the WHOLE conversation
//                                     (docs/skills/conversation-activation.md): turn 3 is asserted to start with the tool already in the tool
//                                     list, with NO search_skills / read_skill call and no SkillActivated, the SkillRestored marker in the
//                                     trace before the first tool call, and a successful generate_guid call whose result is in the answer.
//   skills.mid-conversation-thinking  the same flow on Anthropic with extended thinking (adaptive reasoning effort, and the legacy manual budget
//                                     where the model takes it): the run must not be refused, and the thinking path must have been exercised.
//                                     The retry marker lari.anthropic.thinking_blocks_dropped and the note thinking_off_open_tool_round are
//                                     response notes, not run events: the only outside witness is the Prometheus counter, read when /metrics is on.
//   skills.mid-conversation-cache     per provider, one run with a skill activation in the middle and a control run without one, with a long
//                                     stable system prompt; the per-model-call usage (UsageRecorded: input, output, cache read, cache write) is
//                                     reported call by call; then a later turn of the same session, where the skill is restored at the start of
//                                     the run, is asserted to have a stable prefix from its FIRST call.
//
// The cache expectation the scenario encodes (Anthropic; Gemini and OpenRouter are informational). The cached prefix is tools, then system,
// then messages. read_skill appends the skill tools to the END of the tool list (AppendOnlyTools), which changes the tools block, so the first
// request with the new list cannot read what was cached before it: that call is expected to be a miss (cache read 0, a write of the whole prefix).
// The next call then reads the prefix that call wrote. A run without an activation keeps the prefix and reads more on every call. The first
// part is only RECORDED (a finding is printed when it differs: the numbers are measured, never assumed); the recovery after the activation and
// the control are asserted. Do not read the activation expectation as an invalidation bug: it is the unavoidable cost of changing the tool list.
// A LATER turn of the same session restores the skill before its first request, so its tool list equals the one the previous turn ended with:
// the first call of that turn is asserted to read the cache (no second miss), which is the point of the conversation-level activation.
import { ApiError } from '../lib/client.mjs';
import { activationVerdict, callTable, controlVerdict, firstGuid, formatTable, laterTurnVerdict, readCounter, reportsCache, restoredSkills, rowLine, stablePrompt } from '../lib/skill-cache.mjs';
import { camelKeys, eventsOfType, outputText, startRun, toolCalls, usageOf, waitForRun } from '../lib/runs.mjs';
import { clip } from '../lib/util.mjs';

const SKILL_RULES = 'You are a precise test assistant. Answer briefly. A skill adds tools to you, and it stays active for the rest of the conversation: a skill you already read in this conversation has its tools in your tool list from the start of every later request, so use those tools directly and do not search or read it again. If a request needs a capability that none of your current tools gives you, call search_skills with a keyword (for example "identifier"), then read_skill with the key it returns, then use the tools that skill grants. Never invent the result of a tool, such as an identifier.';
const GUID_PROMPT = 'I need a fresh unique identifier (a GUID) issued by a tool, not one you make up. Reply with only the identifier.';
const messageOf = (response) => response.json?.message ?? response.text ?? '';

/** A real chat target for the model-backed scenarios, or the reason there is none. */
function realReason(ctx) {
  if (ctx.offline) return 'the offline local-echo provider cannot pass a query or a skill key';
  return ctx.chatUnavailableReason();
}

/** The model of a provider: the one chosen for the run when it is the run provider, else the provider default (the cheapest tier). */
const modelOf = (ctx, provider) => (provider === ctx.provider ? ctx.model : provider.defaultModelId);

async function createSkill(t, ctx, suffix, fields = {}) {
  const skillKey = ctx.tmp(`skill-${suffix}`);
  await ctx.client.del(`/api/admin/skills/${encodeURIComponent(skillKey)}`);
  const response = await ctx.client.post('/api/admin/skills', {
    key: skillKey, displayName: 'Identifier issuing', description: 'Issues a fresh unique identifier (GUID). Read this skill to unlock the identifier tool.',
    instructions: 'MIDCONV-SKILL-4471: call generate_guid with no arguments and report the identifier exactly as the tool returned it.',
    allowedTools: ['generate_guid'], tags: ['lari-demo-tmp', 'identifier', 'guid'], isEnabled: true, ...fields
  });
  t.must(`the skill ${suffix} was created`, response.status === 201, `HTTP ${response.status} ${clip(messageOf(response), 200)}`);
  ctx.defer(`delete skill ${skillKey}`, () => ctx.client.del(`/api/admin/skills/${encodeURIComponent(skillKey)}`));
  return response.json;
}

/** The allowed values the host names when it refuses an unknown enum value of an agent field. */
async function allowedValues(ctx, provider, model, field) {
  const body = { name: ctx.tmp('enum-probe'), description: 'probe', chatClientName: provider.name, modelId: model, isEnabled: true, toolNames: [], knowledgeBases: [], tags: ['lari-demo-tmp'], [field]: 'not-a-value' };
  const response = await ctx.client.post('/api/admin/agents', body);
  if (response.json?.id) await ctx.client.del(`/api/admin/agents/${response.json.id}`);
  const match = /Allowed values: ([^.]+)\./.exec(messageOf(response));
  return match ? match[1].split(',').map((value) => value.trim()) : [];
}

/** A transient agent; a refusal of the host is returned as { error } so the caller decides between a failure and a skipped check. */
async function tryAgent(ctx, provider, suffix, body) {
  try {
    return { agent: await ctx.createAgent(suffix, { provider: provider.name, model: modelOf(ctx, provider), body }) };
  } catch (error) {
    if (error instanceof ApiError) return { error: error.message };
    throw error;
  }
}

/** One turn of a conversation: starts a run (in the session when given) and waits for it. */
async function turn(t, ctx, agent, input, sessionId, timeoutMs = 240_000) {
  let started = await startRun(ctx.client, { agent: { name: agent.name }, input, sessionId });
  let done = await waitForRun(ctx.client, started.runId, { timeoutMs });
  t.addRun(started, usageOf(done.events));
  // A provider can end a turn with no content at all ("The model returned no response"): a rare transient of the model, not of the runtime. The turn is
  // repeated once on a fresh session (the run that failed has nothing to continue) and the retry is noted; any other failure is reported as it is.
  if (done.state === 'Failed' && /returned no response/i.test(done.terminal?.message ?? '') && !sessionId) {
    t.note(`the provider returned an empty response for ${agent.name}; the turn was repeated once`);
    started = await startRun(ctx.client, { agent: { name: agent.name }, input });
    done = await waitForRun(ctx.client, started.runId, { timeoutMs });
    t.addRun(started, usageOf(done.events));
  }
  const calls = toolCalls(done.events);
  const activated = eventsOfType(done.events, 'SkillActivated').map((event) => ({ sequence: event.sequence, ...camelKeys(event.data) }));
  const searches = eventsOfType(done.events, 'SkillSearchPerformed').map((event) => ({ sequence: event.sequence, ...camelKeys(event.data) }));
  const restored = restoredSkills(done.events);
  return { started, sessionId: started.sessionId ?? sessionId, done, calls, activated, searches, restored, answer: outputText(done.events, started.runId), events: done.events };
}

const statusOf = (result) => `${result.done.state}: ${result.done.terminal?.message ?? ''}`;
const guidCalls = (result) => result.calls.filter((call) => call.name === 'generate_guid');
const okGuid = (result) => guidCalls(result).find((call) => call.isError === false && firstGuid(call.result));
const same = (a, b) => JSON.stringify([...a].sort()) === JSON.stringify([...b].sort());

/**
 * The checks every "skill in the middle" turn shares. `first` (the turn that reads the skill): search, activation with the granted tool, the tool
 * called after it, the answer using it. Otherwise (a later turn of the same session) the activation must have been RESTORED: the SkillRestored
 * marker in the trace before the first tool call, no search_skills / read_skill call and no SkillActivated, the tool called and successful.
 */
function checkGuidTurn(t, label, skill, result, { first }) {
  const activation = result.activated.find((entry) => entry.skillKey === skill.key);
  t.check(`${label}: the run completed`, result.done.state === 'Completed', statusOf(result));
  if (first) {
    t.check(`${label}: SkillSearchPerformed matched the skill`, result.searches.some((entry) => (entry.matchedKeys ?? []).includes(skill.key)), result.searches);
    t.check(`${label}: SkillActivated names the skill and grants exactly generate_guid`, Boolean(activation) && same(activation.grantedToolNames ?? [], ['generate_guid']), result.activated);
  } else {
    const marker = result.restored.find((entry) => entry.restored.some((item) => item.skillKey === skill.key));
    const restoredEntry = marker?.restored.find((item) => item.skillKey === skill.key);
    t.check(`${label}: the trace shows the restore marker (SkillRestored) naming the skill and granting exactly generate_guid`, Boolean(restoredEntry) && same(restoredEntry.grantedToolNames ?? [], ['generate_guid']), result.restored);
    t.check(`${label}: nothing was dropped at the start of the run`, !marker || (marker.dropped ?? []).length === 0, marker?.dropped);
    t.check(`${label}: the restore marker comes before the first tool call (the tool was offered from the start of the run)`, Boolean(marker) && result.calls.every((entry) => (entry.sequence ?? Infinity) > marker.sequence), { marker: marker?.sequence, calls: result.calls.map((entry) => `${entry.name}@${entry.sequence}`) });
    t.check(`${label}: no search_skills and no read_skill call, no SkillActivated: the activation was restored, not read again`, !result.calls.some((entry) => entry.name === 'read_skill' || entry.name === 'search_skills') && result.activated.length === 0 && result.searches.length === 0, { calls: result.calls.map((entry) => entry.name), activated: result.activated.length });
  }
  const call = okGuid(result);
  t.check(`${label}: generate_guid${first ? ', which the agent did not have before the skill,' : ''} was called and succeeded`, Boolean(call), result.calls.map((entry) => `${entry.name}:${entry.isError}`));
  if (first) t.check(`${label}: no generate_guid call ran before the activation`, !activation || guidCalls(result).every((entry) => (entry.sequence ?? Infinity) > activation.sequence), { activation: activation?.sequence, calls: guidCalls(result).map((entry) => entry.sequence) });
  const guid = firstGuid(call?.result);
  t.check(`${label}: the final answer uses the identifier the tool returned (the model recognised the new tool)`, Boolean(guid) && result.answer.toLowerCase().includes(guid.toLowerCase()), { guid, answer: clip(result.answer, 200) });
  return guid;
}

/** Reads the drop counter of the Anthropic client from /metrics: a number, or null when the host does not expose the endpoint. */
async function readDrops(ctx) {
  const response = await ctx.client.get('/metrics', { auth: false }).catch(() => null);
  if (!response?.ok || !/lari_/.test(response.text)) return null;
  return readCounter(response.text, 'lari_anthropic_thinking_blocks_dropped_total') ?? 0;
}

export const midConversation = [
  {
    id: 'skills.mid-conversation-tools',
    title: 'A skill read in the middle of a conversation grants its tools; the next turn of the session has them from the start of the run, restored without a new read_skill',
    needs: [],
    async run(t, ctx) {
      const reason = realReason(ctx);
      if (reason) t.requiresRealProvider(reason);
      const skill = await createSkill(t, ctx, 'midconv');
      const made = await tryAgent(ctx, ctx.provider, 'skill-midconv', { toolNames: [], systemPrompt: SKILL_RULES, skillBindings: [{ skillKey: skill.key, isEnabled: true }] });
      t.must('the host accepts an agent with a skill binding and no tools of its own', Boolean(made.agent), made.error);

      const first = await turn(t, ctx, made.agent, 'What is 17 plus 25? Reply with only the number.');
      t.check('turn 1 (no skill needed): the run completed with the right answer', first.done.state === 'Completed' && /\b42\b/.test(first.answer), `${statusOf(first)} ${clip(first.answer, 120)}`);
      t.check('turn 1 made no tool call and published no skill event', first.calls.length === 0 && first.searches.length === 0 && first.activated.length === 0, { calls: first.calls.map((call) => call.name), searches: first.searches.length });

      const second = await turn(t, ctx, made.agent, GUID_PROMPT, first.sessionId);
      const guid = checkGuidTurn(t, 'turn 2', skill, second, { first: true });
      const readCall = second.calls.find((call) => call.name === 'read_skill');
      t.check('turn 2: read_skill returned the instructions of the skill', Boolean(readCall) && String(readCall.result).includes('MIDCONV-SKILL-4471'), clip(readCall?.result, 160));

      const third = await turn(t, ctx, made.agent, 'Another one please, a new identifier from the tool, different from the previous one. Reply with only the identifier.', first.sessionId);
      const another = checkGuidTurn(t, 'turn 3 (same session)', skill, third, { first: false });
      t.check('turn 3: the identifier is a new one, not the one of turn 2', Boolean(another) && another !== guid, { guid, another });
      t.metric('turn3Restored', third.restored.length > 0);
      t.metric('callsPerTurn', [first.calls.length, second.calls.length, third.calls.length]);
      t.note(`The activation lives for the conversation: on turn 3 the skill was ${third.restored.length > 0 && third.activated.length === 0 ? 'restored at the start of the run (SkillRestored in the trace) and not read again' : 'NOT restored as expected'}.`);
      t.check('the session is the same for the three turns', first.sessionId && first.sessionId === second.sessionId && second.sessionId === third.sessionId, [first.sessionId, second.sessionId, third.sessionId]);
    }
  },
  {
    id: 'skills.mid-conversation-thinking',
    title: 'The same flow with extended thinking on Anthropic: no refused request, no thinking-signature fallback, the thinking path was exercised, the answer is right',
    needs: [],
    async run(t, ctx) {
      const reason = realReason(ctx);
      if (reason) t.requiresRealProvider(reason);
      const anthropic = ctx.providers.find((provider) => provider.name === 'anthropic' && provider.configured);
      if (!anthropic) t.requiresRealProvider('the anthropic provider is not configured on this host (extended thinking with signed blocks is an Anthropic behaviour)');
      const model = modelOf(ctx, anthropic);
      const skill = await createSkill(t, ctx, 'midconv-think');
      const efforts = await allowedValues(ctx, anthropic, model, 'reasoningEffort');
      const outputs = await allowedValues(ctx, anthropic, model, 'reasoningOutput');
      const effort = efforts.find((value) => /^(low|minimal)$/i.test(value)) ?? efforts[0];
      const output = outputs.find((value) => /summary|full|visible|include/i.test(value)) ?? outputs.find((value) => !/^(none|off|hidden)$/i.test(value));
      t.metric('model', model);

      const variants = [
        { label: 'adaptive thinking', body: effort ? { reasoningEffort: effort, ...(output ? { reasoningOutput: output } : {}) } : null, why: 'the host lists no reasoning effort values' },
        { label: 'manual thinking budget', body: { providerOptions: { ThinkingBudgetTokens: '2048' } }, why: '' }
      ];
      const dropsBefore = await readDrops(ctx);
      for (const variant of variants) {
        const name = variant.label;
        if (!variant.body) {
          t.skipCheck(`${name}: the flow ran`, variant.why);
          continue;
        }
        const made = await tryAgent(ctx, anthropic, `skill-think-${name.startsWith('adaptive') ? 'a' : 'm'}`, { toolNames: [], systemPrompt: SKILL_RULES, skillBindings: [{ skillKey: skill.key, isEnabled: true }], ...variant.body });
        if (!made.agent) {
          t.skipCheck(`${name}: the flow ran`, `the host refused the agent: ${clip(made.error, 200)}`);
          continue;
        }
        const first = await turn(t, ctx, made.agent, 'What is 17 plus 25? Reply with only the number.');
        // A model that does not take the setting is a capability gap, not a refusal of this flow.
        if (first.done.state !== 'Completed' && /thinking|reasoning|effort/i.test(first.done.terminal?.message ?? '')) {
          t.skipCheck(`${name}: the flow ran`, `the model ${model} does not take this setting: ${clip(first.done.terminal?.message, 200)}`);
          continue;
        }
        t.check(`${name}: turn 1 completed with the right answer`, first.done.state === 'Completed' && /\b42\b/.test(first.answer), `${statusOf(first)} ${clip(first.answer, 120)}`);
        const second = await turn(t, ctx, made.agent, GUID_PROMPT, first.sessionId);
        t.check(`${name}: turn 2 was not refused (no failed run, no thinking-signature error)`, second.done.state === 'Completed' && !/signature|thinking/i.test(second.done.terminal?.message ?? ''), statusOf(second));
        const guid = checkGuidTurn(t, `${name}: turn 2`, skill, second, { first: true });
        const activation = second.activated[0];
        const reasoningBefore = second.events.filter((event) => event.type === 'ReasoningDeltaProduced' && activation && event.sequence < activation.sequence).length;
        const rows = callTable(second.events, { activationSequence: activation?.sequence ?? null });
        const reasoningTokens = rows.filter((row) => row.phase === 'before').reduce((sum, row) => sum + row.reasoning, 0);
        if (reasoningBefore > 0 || reasoningTokens > 0) t.check(`${name}: the model reasoned before the activation (the signed-thinking path is exercised)`, true);
        else t.skipCheck(`${name}: the model reasoned before the activation`, 'no reasoning event and no reasoning token before the activation: this model did not think on this prompt, the path was not exercised');
        t.metric(`${name}: reasoning`, { eventsBeforeActivation: reasoningBefore, reasoningTokensBeforeActivation: reasoningTokens, calls: rows.length });
        const third = await turn(t, ctx, made.agent, 'Another one please, a new identifier from the tool, different from the previous one. Reply with only the identifier.', first.sessionId);
        const another = checkGuidTurn(t, `${name}: turn 3`, skill, third, { first: false });
        t.check(`${name}: turn 3 gave a new identifier`, Boolean(another) && another !== guid, { guid, another });
        t.check(`${name}: turn 3 was not refused`, third.done.state === 'Completed', statusOf(third));
      }
      const dropsAfter = await readDrops(ctx);
      if (dropsBefore === null || dropsAfter === null) {
        t.skipCheck('no thinking-signature drop-and-retry (lari_anthropic_thinking_blocks_dropped_total did not grow)', 'the host does not expose /metrics (Lari:Observability:Metrics:Scrape): the drop is a response note and a counter, not a run event, so the trace cannot show it');
      } else t.check('no thinking-signature drop-and-retry: lari_anthropic_thinking_blocks_dropped_total did not grow during the scenario', dropsAfter === dropsBefore, { before: dropsBefore, after: dropsAfter });
      t.note('The note lari.anthropic.thinking_off_open_tool_round (manual budget: thinking is off for the one request after an activation) and the retry marker lari.anthropic.thinking_blocks_dropped are response notes of the client; neither appears in the run trace.');
    }
  },
  {
    id: 'skills.mid-conversation-cache',
    title: 'Prompt cache around a skill activation, call by call per provider (Anthropic asserted, Gemini and OpenRouter informational), with a control run without an activation',
    needs: [],
    async run(t, ctx) {
      const reason = realReason(ctx);
      if (reason) t.requiresRealProvider(reason);
      const skill = await createSkill(t, ctx, 'midconv-cache');
      const providers = ctx.configuredProviders().filter((provider) => provider.name !== 'local-echo' && modelOf(ctx, provider));
      providers.sort((a, b) => (a.name === 'anthropic' ? -1 : 0) - (b.name === 'anthropic' ? -1 : 0));
      if (providers.length === 0) t.requiresRealProvider('no real chat provider with a model is configured');

      for (const provider of providers) {
        const strict = provider.name === 'anthropic';
        const label = provider.name;
        // Informational providers never fail the scenario; Anthropic does.
        const verify = (name, condition, detail) => (strict || condition ? t.check(`${label}: ${name}`, condition, detail) : t.skipCheck(`${label}: ${name} (informational for this provider)`, `not met: ${clip(detail, 200)}`));
        const model = modelOf(ctx, provider);
        t.metric(`${label}.model`, model);
        // A system prompt above the cache minimum of every Anthropic model (4096 tokens at most), identical on every call of the run, with a per-run
        // marker so an earlier run inside the cache lifetime cannot warm the prefix of this one. No {{date}} or memory: nothing changes between calls.
        // The filler comes first, labelled as background text, and the rules come last: a block of nonsense after the rules made claude-haiku-5-5 end the turn with no content.
        const system = `Background reference notes of a workshop. They are filler for a cache test: do not act on them.

${stablePrompt(24_000, `${ctx.stamp}${label}`)}

${SKILL_RULES}
Run marker ${ctx.stamp}-${label}.`;
        const body = { systemPrompt: system };
        if (strict) {
          body.providerOptions = { PromptCaching: 'true' };
          // Thinking would add its own cache invalidators to this measurement; the cache scenario measures the tool list only.
          const none = (await allowedValues(ctx, provider, model, 'reasoningEffort')).find((value) => /^none$/i.test(value));
          if (none) body.reasoningEffort = none;
        }
        const flowA = await tryAgent(ctx, provider, `skill-cache-a-${label}`, { ...body, toolNames: ['get_random_number'], skillBindings: [{ skillKey: skill.key, isEnabled: true }] });
        const control = await tryAgent(ctx, provider, `skill-cache-c-${label}`, { ...body, toolNames: ['get_random_number', 'generate_guid'] });
        if (!flowA.agent || !control.agent) {
          if (strict) t.skipCheck(`${label}: the cache flow ran`, `the host refused the agent (is PromptCaching overridable per agent on this host?): ${clip(flowA.error ?? control.error, 240)}`);
          else t.note(`${label}: the host refused the agent: ${clip(flowA.error ?? control.error, 200)}`);
          continue;
        }

        const steps = 'Work strictly step by step: ONE tool call per message, wait for its result, then do the next step. ';
        const withSkill = await turn(t, ctx, flowA.agent, `${steps}1) get_random_number with min 1 and max 9. 2) get_random_number with min 10 and max 99. 3) search_skills with the query "identifier". 4) read_skill with the key it found. 5) generate_guid. 6) generate_guid again. Then answer with the two numbers and the two identifiers.`);
        const without = await turn(t, ctx, control.agent, `${steps}1) get_random_number with min 1 and max 9. 2) get_random_number with min 10 and max 99. 3) generate_guid. 4) generate_guid again. Then answer with the two numbers and the two identifiers.`);
        verify('the run with an activation in the middle completed', withSkill.done.state === 'Completed', statusOf(withSkill));
        verify('the control run completed', without.done.state === 'Completed', statusOf(without));

        const activation = withSkill.activated.find((entry) => entry.skillKey === skill.key);
        // Strict for every provider: the tool appended after the cached prefix must be usable, whatever the cache did on that call. A run the provider
        // itself refused (no credits, quota) proves nothing about the tool, so it is skipped with the reason instead of failed.
        const guidName = `${label}: the skill was activated in the middle of the run, after the prompt cache was primed, and the model then called the new tool generate_guid successfully`;
        if (withSkill.done.state !== 'Completed') t.skipCheck(guidName, `the run did not complete: ${clip(statusOf(withSkill), 200)}`);
        else t.check(guidName, Boolean(activation) && Boolean(okGuid(withSkill)), withSkill.calls.map((call) => `${call.name}:${call.isError}`));
        const rows = callTable(withSkill.events, { activationSequence: activation?.sequence ?? null });
        const controlRows = callTable(without.events);
        const lines = [...formatTable(rows, `${label} (${model}), run with a skill activation`), '', ...formatTable(controlRows, `${label} (${model}), control run without an activation`)];
        console.log(`\n${lines.join('\n')}\n`);
        for (const row of rows) t.note(`${label} activation run ${rowLine(row)}`);
        for (const row of controlRows) t.note(`${label} control ${rowLine(row)}`);
        t.metric(`${label}.activationRun`, rows);
        t.metric(`${label}.controlRun`, controlRows);

        const active = reportsCache(rows) || reportsCache(controlRows);
        verify('the provider reported cache usage (a cache read or a cache write) for the prompt', active, `no call reported a cache read or write; the prompt may be below the cache minimum of ${model}, or caching is off`);
        if (!active) continue;
        const verdict = activationVerdict(rows);
        const baseline = controlVerdict(controlRows);

        // A later turn of the same session: the skill is restored before its first request, so the tool list is the one the previous turn
        // ended with and the prefix is stable from the first call (no second miss).
        const later = await turn(t, ctx, flowA.agent, 'One more identifier from the tool, please. Reply with only the identifier.', withSkill.sessionId);
        verify('the later turn completed', later.done.state === 'Completed', statusOf(later));
        verify('the later turn restored the skill (SkillRestored) and called generate_guid without reading the skill again', later.restored.some((entry) => entry.restored.some((item) => item.skillKey === skill.key)) && later.activated.length === 0 && !later.calls.some((call) => call.name === 'read_skill') && Boolean(okGuid(later)), { restored: later.restored.length, calls: later.calls.map((call) => `${call.name}:${call.isError}`) });
        const laterRows = callTable(later.events);
        const laterVerdict = laterTurnVerdict(laterRows, rows);
        t.metric(`${label}.laterTurn`, { rows: laterRows, ...laterVerdict });
        for (const row of laterRows) t.note(`${label} later turn ${rowLine(row)}`);
        console.log(`\n${formatTable(laterRows, `${label} (${model}), later turn of the same session (skill restored at the start of the run)`).join('\n')}\n`);
        verify('later turn: the first call reads the cache (the prefix is stable from the first call: the restored tools are in the list from the start)', laterVerdict.firstCallReads, laterRows.map(rowLine));
        verify('later turn: the first call reads at least what the last call of the previous turn read (the tools block did not change)', laterVerdict.readsAtLeastPrevious, { previous: rows.at(-1) && rowLine(rows.at(-1)), later: laterRows.map(rowLine) });
        verify('later turn: every call reads the cache', laterVerdict.everyCallReads, laterRows.map(rowLine));
        // The same second turn without any skill: what a plain conversation does at the start of its next turn, so a miss there is not the skill's doing.
        const controlLater = await turn(t, ctx, control.agent, 'One more identifier from the tool, please. Reply with only the identifier.', without.sessionId);
        const controlLaterRows = callTable(controlLater.events);
        const controlLaterVerdict = laterTurnVerdict(controlLaterRows, controlRows);
        t.metric(`${label}.controlLaterTurn`, { rows: controlLaterRows, ...controlLaterVerdict });
        for (const row of controlLaterRows) t.note(`${label} control later turn ${rowLine(row)}`);
        console.log(`\n${formatTable(controlLaterRows, `${label} (${model}), later turn of the control session (no skill)`).join('\n')}\n`);
        t.metric(`${label}.verdict`, { ...verdict, control: baseline });
        verify(`at least two calls ran before the activation and two after it (before ${verdict.before}, after ${verdict.after + (rows.some((row) => row.phase === 'activation') ? 1 : 0)})`, verdict.before >= 2 && verdict.after >= 1 && rows.some((row) => row.phase === 'activation'), rows.map(rowLine));
        verify('before the activation the prefix is stable: every call from the second one on reads the cache', verdict.beforeStable, rows.filter((row) => row.phase === 'before').map(rowLine));
        verify('after the activation the cache is read again (the call after the first call with the new tools reads)', verdict.recovered, rows.filter((row) => row.phase !== 'before').map(rowLine));
        verify('control run, no activation: from the second call on every call reads the cache and the read never shrinks', baseline.everyCallReads && baseline.nonDecreasing, controlRows.map(rowLine));
        verify('control run: the cache read grows as the conversation grows', baseline.grows, controlRows.map(rowLine));
        // Recorded, not asserted: the expected miss on the call that carries the appended tools. A different number is a finding, not a failure.
        const expected = strict ? 'miss' : null;
        t.note(`${label}: activation call = ${verdict.activation}${expected ? ` (expected ${expected}: the appended tools change the tools block, the first block of the prefix)` : ''}.`);
        if (strict && verdict.activation !== expected) ctx.finding(`skills.mid-conversation-cache (${label}): the first call with the appended skill tools was a ${verdict.activation}, not the expected miss; see docs/skills/prompt-caching.md and the report metrics for the numbers.`);
      }
    }
  }
];
