// Unit tests of the pure helpers of the hooks and skills scenarios of the real-world validation (no host, no network, no provider):
// the hook definitions and condition catalogue, the audit witness, the SKILL.md writer and reader, and that the new suites load.
import assert from 'node:assert/strict';
import { test } from 'node:test';
import { HOOK_LIMITS, HOOK_REPORT_EVENTS, PER_DELTA_EVENTS, auditHits, comparisons, hookDef, hookRuns, invalidConditions, manyHooks, nested, probeHook, probeMarker, triggerPrompt, validConditions } from '../real-tests/lib/hook-cases.mjs';
import { buildSkillMarkdown, parseSkillMarkdown } from '../real-tests/lib/skill-markdown.mjs';

test('a hook definition carries only the fields that were given', () => {
  assert.deepEqual(hookDef({ name: 'a', eventType: 'RunStarted', target: 't' }), { name: 'a', eventType: 'RunStarted', actionType: 'ExecuteTool', target: 't', isEnabled: true });
  const probe = probeHook({ name: 'p', eventType: 'ToolCallCompleted', marker: 'm', condition: "tool == 'x'" });
  assert.equal(probe.target, 'search_memory');
  assert.deepEqual(probe.arguments, { query: 'm' });
  assert.equal(probe.condition, "tool == 'x'");
});

test('the condition catalogue stays inside the documented limits on the valid side and outside them on the invalid side', () => {
  assert.equal(comparisons(8).split(' or ').length, 8);
  assert.equal(comparisons(9).split(' or ').length, 9);
  assert.equal(nested(4).match(/\(/g).length, 4);
  const valid = validConditions();
  assert.ok(valid.every((entry) => entry.condition.trim().length <= HOOK_LIMITS.conditionLength));
  assert.ok(valid.some((entry) => entry.condition === comparisons(HOOK_LIMITS.comparisons)));
  assert.ok(valid.some((entry) => entry.condition === nested(HOOK_LIMITS.nesting)));
  const invalid = invalidConditions();
  assert.ok(invalid.some((entry) => entry.condition.length > HOOK_LIMITS.conditionLength));
  assert.ok(invalid.some((entry) => entry.condition === comparisons(HOOK_LIMITS.comparisons + 1)));
  assert.ok(invalid.some((entry) => entry.condition === nested(HOOK_LIMITS.nesting + 1)));
  assert.equal(new Set(invalid.map((entry) => entry.label)).size, invalid.length);
});

test('markers are unique per case and the audit witness finds only search entries that carry the marker', () => {
  const a = probeMarker('20260101t000000', 'a');
  const b = probeMarker('20260101t000000', 'b');
  assert.notEqual(a, b);
  const entries = [
    { action: 'Search', detail: a.toUpperCase() },
    { action: 'Write', detail: a },
    { action: 'Search', detail: b },
    { action: 1, detail: `${a} and more` }
  ];
  assert.equal(auditHits(entries, a).length, 2);
  assert.equal(auditHits(entries, b).length, 1);
  assert.equal(auditHits(null, a).length, 0);
});

test('manyHooks builds distinct names and the per-delta events are the two streamed ones', () => {
  const hooks = manyHooks(HOOK_LIMITS.hooksPerAgent + 1);
  assert.equal(hooks.length, 11);
  assert.equal(new Set(hooks.map((hook) => hook.name)).size, 11);
  assert.deepEqual(PER_DELTA_EVENTS, ['OutputDeltaProduced', 'ReasoningDeltaProduced']);
  assert.match(triggerPrompt(true), /tool:get_current_datetime/);
  assert.doesNotMatch(triggerPrompt(false), /tool:/);
});

test('SKILL.md: what the writer builds the reader reads back, including quoting and the body', () => {
  const skill = {
    name: 'lari-demo-tmp-x', displayName: 'Round: trip', description: 'A skill: with a colon', allowedTools: ['get_current_datetime', 'generate_guid'],
    tags: ['lari-demo-tmp', 'roundtrip'], version: 3, body: '# Title\n\n    indented code\nlast line  \n'
  };
  const text = buildSkillMarkdown(skill);
  assert.match(text, /^---\nname: lari-demo-tmp-x\n/);
  assert.match(text, /allowed-tools:\n {2}- get_current_datetime\n {2}- generate_guid\n/);
  assert.match(text, /tags: \[lari-demo-tmp, roundtrip\]/);
  const parsed = parseSkillMarkdown(text);
  assert.deepEqual(parsed, { name: skill.name, displayName: skill.displayName, description: skill.description, allowedTools: skill.allowedTools, tags: skill.tags, version: 3, body: skill.body });
});

test('SKILL.md: a file without a frontmatter block, or with one that is not closed, is refused', () => {
  assert.throws(() => parseSkillMarkdown('# just text'), /does not start/);
  assert.throws(() => parseSkillMarkdown('---\nname: a\n'), /not closed/);
  assert.match(buildSkillMarkdown({ name: 'a', description: 'd', body: 'b', extraFrontmatter: ['author: someone'] }), /author: someone\n---/);
});

test('the hooks and skills suites load with unique scenario ids and a title and needs on each', async () => {
  const seen = new Set();
  for (const name of ['hooks', 'skills']) {
    const module = await import(`../real-tests/scenarios/${name}.mjs`);
    assert.equal(module.suite, name);
    assert.ok(module.scenarios.length >= 4);
    for (const scenario of module.scenarios) {
      assert.match(scenario.id, new RegExp(`^${name}\\.[a-z-]+$`));
      assert.ok(scenario.title && typeof scenario.run === 'function' && Array.isArray(scenario.needs));
      assert.ok(!seen.has(scenario.id), scenario.id);
      seen.add(scenario.id);
    }
  }
});

test('hookRuns groups the hook events of a run by hook and checks that each start has its end after it', () => {
  assert.deepEqual(HOOK_REPORT_EVENTS, ['HookStarted', 'HookCompleted', 'HookFailed']);
  const events = [
    { type: 'RunStarted', sequence: 1 },
    { type: 'HookStarted', sequence: 2, data: { hookName: 'a' } },
    { type: 'HookCompleted', sequence: 3, data: { hookName: 'a', outcome: 'completed', durationMs: 4 } },
    { type: 'HookStarted', sequence: 4, data: { hookName: 'b' } },
    { type: 'HookFailed', sequence: 5, data: { hookName: 'b', outcome: 'failed', error: 'refused' } },
    { type: 'HookStarted', sequence: 6, data: { hookName: 'c' } }
  ];
  const runs = hookRuns(events);
  assert.deepEqual(Object.keys(runs).sort(), ['a', 'b', 'c']);
  assert.equal(runs.a.paired, true);
  assert.equal(runs.a.type, 'HookCompleted');
  assert.equal(runs.b.type, 'HookFailed');
  assert.equal(runs.b.error, 'refused');
  assert.equal(runs.c.paired, false);
  assert.deepEqual(hookRuns([{ type: 'RunStarted', sequence: 1 }]), {});
});
