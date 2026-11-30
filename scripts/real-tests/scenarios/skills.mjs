// Skills, deeper than agents.skills: the SKILL.md import and export round trip through the admin routes, a binding whose ToolOverride
// NARROWS the allowed tools of the skill (never widens them), an agent without the binding that cannot read the skill, and the
// SkillSearchPerformed and SkillActivated events (docs/skills/index.md). Everything here uses transient skills and agents
// (`lari-demo-tmp-skill-*`): the stable skill of the base data is never imported over (an import replaces the record and bumps its
// version, which would make the next seed write).
//
// With the offline local-echo provider only what needs no tool arguments can run (it calls `tool:<name>` with none, so it cannot pass
// a skill key or a query): the scenarios check the storage and the "tool not offered" answer, and the event checks are
// requires-real-provider. The real-model runs are small: a transient agent with no tools except the skill tools.
import { ApiError } from '../lib/client.mjs';
import { buildSkillMarkdown, parseSkillMarkdown } from '../lib/skill-markdown.mjs';
import { camelKeys, eventsOfType, outputText, startRun, toolCalls, usageOf, waitForRun } from '../lib/runs.mjs';
import { clip } from '../lib/util.mjs';
import { midConversation } from './skills-midconv.mjs';

export const suite = 'skills';

const NOT_AVAILABLE = 'That skill is not available for this agent.';
const key = (ctx, suffix) => ctx.tmp(`skill-${suffix}`);
const messageOf = (response) => response.json?.message ?? response.text ?? '';
const same = (a, b) => JSON.stringify([...a].sort()) === JSON.stringify([...b].sort());

/** A real chat model for the event and narrowing runs, or null (offline or not configured). */
const realTarget = (ctx) => (ctx.offline || ctx.chatUnavailableReason() ? null : { provider: ctx.provider.name, model: ctx.model });

/** The offline provider when the host has it, else the real one; null when there is no chat provider. */
function echoTarget(ctx) {
  const local = ctx.providers.find((provider) => provider.name === 'local-echo' && provider.configured);
  if (local) return { provider: local.name, model: local.defaultModelId ?? 'local-echo-1', local: true };
  return ctx.chatUnavailableReason() ? null : { provider: ctx.provider.name, model: ctx.model, local: ctx.offline };
}

/** Creates a transient skill through the admin route and registers its removal. */
async function createSkill(t, ctx, suffix, fields = {}) {
  const skillKey = key(ctx, suffix);
  await ctx.client.del(`/api/admin/skills/${encodeURIComponent(skillKey)}`);
  const response = await ctx.client.post('/api/admin/skills', {
    key: skillKey, displayName: `Validation skill ${suffix}`, description: `Validation skill ${suffix}.`, instructions: `Instructions of ${suffix}.`, allowedTools: [], tags: ['lari-demo-tmp'], isEnabled: true, ...fields
  });
  t.must(`the skill ${suffix} was created`, response.status === 201, `HTTP ${response.status} ${clip(messageOf(response), 200)}`);
  ctx.defer(`delete skill ${skillKey}`, () => ctx.client.del(`/api/admin/skills/${encodeURIComponent(skillKey)}`));
  return response.json;
}

/** A transient agent with skill bindings (and no tools of its own: the skill tools are offered by the bindings). */
async function skillAgent(t, ctx, target, suffix, skillBindings) {
  try {
    return await ctx.createAgent(suffix, { provider: target.provider, model: target.model, body: { toolNames: [], skillBindings } });
  } catch (error) {
    if (error instanceof ApiError) t.must(`the host accepts the skill bindings of ${suffix}`, false, error.message);
    throw error;
  }
}

async function runOnce(t, ctx, agent, input, timeoutMs = 240_000) {
  const started = await startRun(ctx.client, { agent: { name: agent.name }, input });
  const done = await waitForRun(ctx.client, started.runId, { timeoutMs });
  t.addRun(started, usageOf(done.events));
  return { started, done, calls: toolCalls(done.events), answer: outputText(done.events, started.runId) };
}

const storedAgent = async (ctx, id) => ((await ctx.client.get('/api/admin/agents', { expect: 200 })).json ?? []).find((agent) => agent.id === id);

async function importFiles(ctx, files) {
  const form = new FormData();
  for (const { name, text } of files) form.append('files', new Blob([text], { type: 'text/markdown' }), name);
  return ctx.client.request('POST', '/api/admin/skills/import', { form });
}

export const scenarios = [
  {
    id: 'skills.import-export',
    title: 'SKILL.md import and export round trip: lossless content, versions, warnings, per-file errors',
    needs: [],
    async run(t, ctx) {
      const skillKey = key(ctx, 'roundtrip');
      const other = key(ctx, 'roundtrip-b');
      await ctx.client.del(`/api/admin/skills/${encodeURIComponent(skillKey)}`);
      await ctx.client.del(`/api/admin/skills/${encodeURIComponent(other)}`);
      ctx.defer(`delete skill ${skillKey}`, () => ctx.client.del(`/api/admin/skills/${encodeURIComponent(skillKey)}`));
      ctx.defer(`delete skill ${other}`, () => ctx.client.del(`/api/admin/skills/${encodeURIComponent(other)}`));
      const body = '# Round trip\n\nStep one.\n\n    indented block\n\nLast line with trailing spaces  \n';
      const source = { name: skillKey, displayName: 'Round trip skill', description: 'Round trip skill of the validation harness: zebra-quartz.', allowedTools: ['get_current_datetime', 'generate_guid'], tags: ['lari-demo-tmp', 'roundtrip'], version: 7, body, extraFrontmatter: ['author: the harness'] };

      const imported = await importFiles(ctx, [{ name: 'SKILL.md', text: buildSkillMarkdown(source) }]);
      const result = imported.json?.[0];
      t.must('the import answered 200 with one result for the file that succeeded', imported.status === 200 && result?.success === true && result.key === skillKey, `HTTP ${imported.status} ${clip(imported.text, 300)}`);
      t.check('the result carries the file name', result.fileName === 'SKILL.md', result);
      t.check("an unknown frontmatter key is ignored with a warning ('author')", (result.warnings ?? []).some((warning) => /author/.test(warning) && /ignored/i.test(warning)), result.warnings);

      const skill = (await ctx.client.get(`/api/admin/skills/${encodeURIComponent(skillKey)}`, { expect: 200 })).json;
      t.check('the key, display name, description, allowed tools and tags are the ones of the file', skill.key === skillKey && skill.displayName === source.displayName && skill.description === source.description && same(skill.allowedTools, source.allowedTools) && same(skill.tags, source.tags), skill);
      t.check('the instructions are the Markdown body, byte for byte', skill.instructions === body, { expected: body, actual: skill.instructions });
      t.check('a new key starts at version 1 whatever the frontmatter says (it said 7)', skill.version === 1, skill.version);
      t.check('the source is recorded as ImportedMarkdown', /ImportedMarkdown/i.test(String(skill.sourceFormat)) || skill.sourceFormat === 1, skill.sourceFormat);
      t.check('an imported skill is enabled and tenant-owned (not shared)', skill.isEnabled === true && skill.isShared === false, { isEnabled: skill.isEnabled, isShared: skill.isShared });

      const exported = await ctx.client.get(`/api/admin/skills/${encodeURIComponent(skillKey)}/export`, { expect: 200 });
      t.check('the export is a text/markdown file named after the key', /text\/markdown/i.test(exported.headers.get('content-type') ?? '') && (exported.headers.get('content-disposition') ?? '').includes(skillKey), { type: exported.headers.get('content-type'), disposition: exported.headers.get('content-disposition') });
      let parsed = null;
      try {
        parsed = parseSkillMarkdown(exported.text);
      } catch (error) {
        t.check('the export is a readable SKILL.md', false, error.message);
      }
      t.check('the export carries the key, display name, description, allowed tools, tags, version and the body', parsed && parsed.name === skillKey && parsed.displayName === source.displayName && parsed.description === source.description && same(parsed.allowedTools, source.allowedTools) && same(parsed.tags, source.tags) && parsed.version === 1 && parsed.body === body, parsed);
      t.check('the export leaves out the enabled state and the owner module (not part of the file format)', !/enabled|owner/i.test(exported.text.split('\n---')[0]), clip(exported.text, 300));

      // Delete and import the export again: the same instructions and supported fields come back.
      await ctx.client.del(`/api/admin/skills/${encodeURIComponent(skillKey)}`, { expect: 204 });
      const again = await importFiles(ctx, [{ name: 'exported.md', text: exported.text }]);
      t.check('the export imports again', again.json?.[0]?.success === true && again.json[0].key === skillKey, clip(again.text, 300));
      const restored = (await ctx.client.get(`/api/admin/skills/${encodeURIComponent(skillKey)}`, { expect: 200 })).json;
      t.check('round trip: the restored skill has the same instructions and supported fields', restored.instructions === skill.instructions && restored.description === skill.description && restored.displayName === skill.displayName && same(restored.allowedTools, skill.allowedTools) && same(restored.tags, skill.tags), restored);

      // An existing key is replaced and its version increments.
      const edited = await importFiles(ctx, [{ name: 'SKILL.md', text: buildSkillMarkdown({ ...source, description: 'Replaced description of the round trip skill.', body: 'Replaced body.\n', version: undefined }) }]);
      const replaced = (await ctx.client.get(`/api/admin/skills/${encodeURIComponent(skillKey)}`, { expect: 200 })).json;
      t.check('importing a key the tenant already owns replaces it and increments the version', edited.json?.[0]?.success === true && replaced.version === 2 && replaced.description.startsWith('Replaced') && replaced.instructions === 'Replaced body.\n', { version: replaced.version, description: replaced.description });

      // Each file is processed alone: a malformed file and an oversized one do not stop a good one.
      const oversized = buildSkillMarkdown({ name: key(ctx, 'roundtrip-big'), description: 'Too large.', body: 'x'.repeat(81_000) });
      const mixed = await importFiles(ctx, [
        { name: 'no-frontmatter.md', text: '# A file without a frontmatter block' },
        { name: 'good.md', text: buildSkillMarkdown({ name: other, description: 'The good one.', body: 'Good body.\n' }) },
        { name: 'no-description.md', text: '---\nname: lari-demo-tmp-skill-nodesc\n---\n\nBody.\n' },
        { name: 'oversized.md', text: oversized }
      ]);
      const results = mixed.json ?? [];
      t.check('a request with four files answers one result per file, in order', mixed.status === 200 && results.map((entry) => entry.fileName).join() === 'no-frontmatter.md,good.md,no-description.md,oversized.md', results);
      t.check('the malformed file fails alone with a message about the frontmatter', results[0]?.success === false && /frontmatter/i.test(results[0].error ?? ''), results[0]);
      t.check('the good file in the same request still succeeds', results[1]?.success === true && results[1].key === other, results[1]);
      t.check("the file without a description fails alone ('description' is required)", results[2]?.success === false && /description/i.test(results[2].error ?? ''), results[2]);
      t.check('the file over the size limit fails alone with the limit in the message', results[3]?.success === false && /maximum supported size/i.test(results[3].error ?? ''), results[3]);
      t.check('only the good file was stored', (await ctx.client.get(`/api/admin/skills/${encodeURIComponent(other)}`)).status === 200 && (await ctx.client.get('/api/admin/skills/lari-demo-tmp-skill-nodesc')).status === 404, 'stored files');

      const missing = await ctx.client.get(`/api/admin/skills/${encodeURIComponent(key(ctx, 'does-not-exist'))}/export`);
      t.check('exporting a key that does not exist is 404', missing.status === 404, missing.status);
    }
  },
  {
    id: 'skills.narrow-allowlist',
    title: 'A binding ToolOverride narrows the tools a skill grants (never widens), and a tool is unavailable until read_skill grants it',
    needs: [],
    async run(t, ctx) {
      const skill = await createSkill(t, ctx, 'narrow', {
        description: 'Narrowing skill of the validation harness: read it to unlock the time tool.',
        instructions: 'NARROW-SKILL-6173: you may now use the time tool.',
        allowedTools: ['get_current_datetime', 'generate_guid']
      });
      // The override keeps one of the skill's tools and names one the skill does not allow: the intersection is the only thing granted.
      const override = ['get_current_datetime', 'get_random_number'];
      const binding = [{ skillKey: skill.key, isEnabled: true, toolOverride: override }];
      const echo = echoTarget(ctx);
      if (!echo) t.requiresRealProvider(ctx.chatUnavailableReason());

      const cheap = await skillAgent(t, ctx, echo, 'skill-narrow-echo', binding);
      const stored = (await storedAgent(ctx, cheap.id)).skillBindings ?? [];
      t.check('the agent stores the binding with its tool override', stored.length === 1 && stored[0].skillKey === skill.key && stored[0].isEnabled === true && same(stored[0].toolOverride ?? [], override), stored);
      const wide = await ctx.client.post('/api/admin/agents', { name: ctx.tmp('skill-narrow-bad'), description: 'x', systemPrompt: 'x', chatClientName: echo.provider, modelId: echo.model, isEnabled: true, toolNames: [], knowledgeBases: [], tags: ['lari-demo-tmp'], skillBindings: [{ skillKey: key(ctx, 'does-not-exist'), isEnabled: true }] });
      if (wide.json?.id) await ctx.client.del(`/api/admin/agents/${wide.json.id}`);
      t.check('a binding to a skill that does not exist is refused with 400', wide.status === 400 && /skill/i.test(messageOf(wide)), `HTTP ${wide.status} ${clip(messageOf(wide), 160)}`);

      // Before read_skill the skill's tools are not offered at all: the offline provider says so for the tool the skill would grant.
      if (echo.local) {
        const before = await runOnce(t, ctx, cheap, 'Use the time tool. tool:get_current_datetime');
        t.check('before read_skill the tool the skill grants is not offered (get_current_datetime is not available to this agent)', /not available to this agent/i.test(before.answer) && !before.calls.some((call) => call.name === 'get_current_datetime'), clip(before.answer, 200));
        t.check('the skill tools are offered by the binding (search_skills is callable)', (await runOnce(t, ctx, cheap, 'Find a skill. tool:search_skills')).calls.some((call) => call.name === 'search_skills'), 'search_skills');
      } else t.skipCheck('before read_skill the skill tools are offered and the tool of the skill is not', 'the offline local-echo provider is not enabled on this host', 'requires-real-provider');

      const real = realTarget(ctx);
      if (!real) {
        t.skipCheck('read_skill grants exactly the intersection (get_current_datetime); the narrowed-away tool and the tool the skill never allowed stay unavailable', 'needs a real model: the offline provider cannot pass the skill key', 'requires-real-provider');
        return;
      }
      const agent = await skillAgent(t, ctx, real, 'skill-narrow', binding);
      const { done, calls } = await runOnce(t, ctx, agent, `First call read_skill with the key "${skill.key}". Then call get_current_datetime, generate_guid and get_random_number once each; a tool that is not available to you must be skipped. Finally say, per tool, whether it worked.`);
      t.check('the run completed', done.state === 'Completed', `${done.state}: ${done.terminal?.message ?? ''}`);
      const activated = eventsOfType(done.events, 'SkillActivated').find((event) => camelKeys(event.data).skillKey === skill.key);
      const granted = camelKeys(activated?.data).grantedToolNames ?? [];
      t.check('SkillActivated names the skill and grants only the intersection of the skill tools and the override (get_current_datetime)', Boolean(activated) && same(granted, ['get_current_datetime']), activated?.data ?? 'no SkillActivated event');
      t.check('the allowed tool works after read_skill (get_current_datetime succeeded)', calls.some((call) => call.name === 'get_current_datetime' && call.isError === false), calls.map((call) => `${call.name}:${call.isError}`));
      t.check('the tool the override dropped stays unavailable (no successful generate_guid)', !calls.some((call) => call.name === 'generate_guid' && call.isError === false), calls.map((call) => `${call.name}:${call.isError}`));
      t.check('the tool only the override named stays unavailable (the override cannot widen: no successful get_random_number)', !calls.some((call) => call.name === 'get_random_number' && call.isError === false), calls.map((call) => `${call.name}:${call.isError}`));
      const readCall = calls.find((call) => call.name === 'read_skill');
      t.check('read_skill returned the instructions of the skill', Boolean(readCall) && String(readCall.result).includes('NARROW-SKILL-6173'), clip(readCall?.result, 160));
    }
  },
  {
    id: 'skills.binding-isolation',
    title: 'Without the binding a skill cannot be read: no skill tools, an unbound key, a disabled binding; no activation event',
    needs: [],
    async run(t, ctx) {
      const bound = await createSkill(t, ctx, 'bound', { description: 'The skill the agent is bound to.', instructions: 'BOUND-SKILL-2210: the bound skill.' });
      const hidden = await createSkill(t, ctx, 'hidden', { description: 'A skill no agent of this scenario is bound to.', instructions: 'HIDDEN-SKILL-9042: you must not see this.' });
      const disabledBinding = await createSkill(t, ctx, 'binding-off', { description: 'A skill whose binding on the agent is disabled.', instructions: 'BINDING-OFF-5518: you must not see this either.' });
      const echo = echoTarget(ctx);
      if (!echo) t.requiresRealProvider(ctx.chatUnavailableReason());

      // An agent with no binding is not offered search_skills or read_skill at all.
      if (echo.local) {
        const none = await ctx.createAgent('skill-unbound', { provider: echo.provider, model: echo.model, body: { toolNames: [] } });
        const search = await runOnce(t, ctx, none, 'Find a skill. tool:search_skills');
        const read = await runOnce(t, ctx, none, 'Read a skill. tool:read_skill');
        t.check('an agent without a binding is not offered search_skills (not available to this agent)', /not available to this agent/i.test(search.answer) && search.calls.length === 0, clip(search.answer, 200));
        t.check('an agent without a binding is not offered read_skill (not available to this agent)', /not available to this agent/i.test(read.answer) && read.calls.length === 0, clip(read.answer, 200));
        t.check('no skill event was published for either run', [...search.done.events, ...read.done.events].every((event) => !/^Skill/.test(event.type)), 'a Skill event');
      } else t.skipCheck('an agent without a binding is not offered the skill tools', 'the offline local-echo provider is not enabled on this host', 'requires-real-provider');

      const bindings = [{ skillKey: bound.key, isEnabled: true }, { skillKey: disabledBinding.key, isEnabled: false }];
      const cheap = await skillAgent(t, ctx, echo, 'skill-isolation-echo', bindings);
      const stored = (await storedAgent(ctx, cheap.id)).skillBindings ?? [];
      t.check('the agent stores the enabled binding and the disabled one', stored.length === 2 && stored.some((entry) => entry.skillKey === bound.key && entry.isEnabled) && stored.some((entry) => entry.skillKey === disabledBinding.key && entry.isEnabled === false), stored);

      const real = realTarget(ctx);
      if (!real) {
        t.skipCheck('read_skill of an unbound key and of a disabled binding returns the not-available text and activates nothing', 'needs a real model: the offline provider cannot pass the skill key', 'requires-real-provider');
        return;
      }
      const agent = await skillAgent(t, ctx, real, 'skill-isolation', bindings);
      const { done, calls, answer } = await runOnce(t, ctx, agent, `Call read_skill three times, in this order, with the keys "${hidden.key}", "${disabledBinding.key}" and "${bound.key}". Quote what each call returned, word for word.`);
      t.check('the run completed', done.state === 'Completed', `${done.state}: ${done.terminal?.message ?? ''}`);
      const result = (name) => calls.find((call) => call.name === 'read_skill' && String(call.args?.key ?? '').trim() === name)?.result;
      t.check('read_skill of a skill the agent is not bound to answers that it is not available (and not its instructions)', result(hidden.key) === NOT_AVAILABLE, clip(result(hidden.key), 160));
      t.check('read_skill of a skill whose binding is disabled answers that it is not available', result(disabledBinding.key) === NOT_AVAILABLE, clip(result(disabledBinding.key), 160));
      t.check('read_skill of the bound skill returns its instructions', String(result(bound.key) ?? '').includes('BOUND-SKILL-2210'), clip(result(bound.key), 160));
      t.check('only the bound skill was activated (no SkillActivated for the other two)', same(eventsOfType(done.events, 'SkillActivated').map((event) => camelKeys(event.data).skillKey), [bound.key]), eventsOfType(done.events, 'SkillActivated').map((event) => event.data));
      t.check('the instructions of the unavailable skills never reached the run (not in any tool result or in the answer)', !/HIDDEN-SKILL-9042|BINDING-OFF-5518/.test(`${calls.map((call) => call.result).join('\n')}\n${answer}`), clip(answer, 200));
    }
  },
  {
    id: 'skills.events',
    title: 'SkillSearchPerformed (query and matched keys, also an empty match) and SkillActivated (key and granted tools) in the run trace',
    needs: [],
    async run(t, ctx) {
      const hit = await createSkill(t, ctx, 'events-a', { description: 'Zebra-quartz protocol of the validation harness.', instructions: 'EVENTS-SKILL-3306: the zebra-quartz protocol.', allowedTools: ['get_current_datetime'], tags: ['lari-demo-tmp', 'zebra-quartz'] });
      const miss = await createSkill(t, ctx, 'events-b', { description: 'An unrelated skill about llamas.', instructions: 'EVENTS-OTHER-7781.', tags: ['lari-demo-tmp', 'llama'] });
      const echo = echoTarget(ctx);
      if (!echo) t.requiresRealProvider(ctx.chatUnavailableReason());
      const bindings = [{ skillKey: hit.key, isEnabled: true }, { skillKey: miss.key, isEnabled: true }];
      const cheap = await skillAgent(t, ctx, echo, 'skill-events-echo', bindings);
      const stored = (await storedAgent(ctx, cheap.id)).skillBindings ?? [];
      t.check('the agent stores both bindings', stored.length === 2, stored);
      if (echo.local) {
        const probe = await runOnce(t, ctx, cheap, 'Find a skill. tool:search_skills');
        t.check('search_skills is offered by the binding (offline, without a query it is only a tool call, not a search)', probe.calls.some((call) => call.name === 'search_skills'), probe.calls.map((call) => call.name));
      }

      const real = realTarget(ctx);
      if (!real) {
        t.skipCheck('SkillSearchPerformed carries the query and the matched keys; SkillActivated carries the key and the granted tools', 'needs a real model: the offline provider cannot pass a query or a key', 'requires-real-provider');
        return;
      }
      const agent = await skillAgent(t, ctx, real, 'skill-events', bindings);
      const { done, calls } = await runOnce(t, ctx, agent, `Do these in order: call search_skills with the query "zebra-quartz"; call search_skills with the query "no-such-topic-xyzzy"; then call read_skill with the key of the skill the first search found. Finish with the single word done.`);
      t.check('the run completed', done.state === 'Completed', `${done.state}: ${done.terminal?.message ?? ''}`);
      const searches = eventsOfType(done.events, 'SkillSearchPerformed').map((event) => ({ sequence: event.sequence, query: camelKeys(event.data).query, matched: camelKeys(event.data).matchedKeys ?? [] }));
      const first = searches.find((entry) => /zebra-quartz/i.test(entry.query ?? ''));
      const second = searches.find((entry) => /xyzzy/i.test(entry.query ?? ''));
      t.check('SkillSearchPerformed for the first search carries the query and only the matching bound skill', Boolean(first) && same(first.matched, [hit.key]), searches);
      t.check('SkillSearchPerformed for a search with no match carries an empty list of keys', Boolean(second) && second.matched.length === 0, searches);
      const activated = eventsOfType(done.events, 'SkillActivated');
      const event = activated.find((entry) => camelKeys(entry.data).skillKey === hit.key);
      t.check('SkillActivated names the skill that was read and the tools it grants (get_current_datetime)', Boolean(event) && same(camelKeys(event.data).grantedToolNames ?? [], ['get_current_datetime']) && activated.length === 1, activated.map((entry) => entry.data));
      t.check('the activation comes after the first search in the trace', Boolean(first) && Boolean(event) && event.sequence > first.sequence, { search: first?.sequence, activated: event?.sequence });
      t.check('the read_skill call returned the instructions of the skill', calls.some((call) => call.name === 'read_skill' && String(call.result).includes('EVENTS-SKILL-3306')), calls.map((call) => call.name));
    }
  },
  ...midConversation
];
