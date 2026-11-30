// Unit tests of the pure helpers of skills.mid-conversation-* (scripts/real-tests/lib/skill-cache.mjs): no host, no network, no provider.
import assert from 'node:assert/strict';
import { test } from 'node:test';
import { activationVerdict, callTable, controlVerdict, firstGuid, formatTable, laterTurnVerdict, readCounter, readShare, reportsCache, restoredSkills, stablePrompt } from '../real-tests/lib/skill-cache.mjs';
import { scenarios } from '../real-tests/scenarios/skills.mjs';

const usage = (sequence, input, cacheRead, cacheWrite, output = 10, extra = {}) => ({ type: 'UsageRecorded', sequence, data: { tokens: { inputTokens: input, outputTokens: output, cacheReadTokens: cacheRead, cacheWriteTokens: cacheWrite, ...extra } } });

test('the stable prompt is deterministic, of the asked size, and differs per seed', () => {
  assert.equal(stablePrompt(5000, 'a'), stablePrompt(5000, 'a'));
  assert.equal(stablePrompt(5000, 'a').length, 5000);
  assert.notEqual(stablePrompt(5000, 'a'), stablePrompt(5000, 'b'));
  assert.ok(stablePrompt(24_000, 'x').split('\n').length > 100);
});

test('the call table has one row per UsageRecorded in trace order, and the phases follow the SkillActivated sequence', () => {
  const events = [
    usage(40, 50, 900, 0),
    usage(10, 1000, 0, 4000),
    { type: 'ToolCallCompleted', sequence: 45, data: {} },
    usage(20, 60, 4000, 100),
    usage(30, 70, 4100, 80),
    usage(50, 80, 0, 4300),
    usage(60, 90, 4300, 40)
  ];
  const rows = callTable(events, { activationSequence: 35 });
  assert.deepEqual(rows.map((row) => [row.call, row.sequence, row.phase]), [[1, 10, 'before'], [2, 20, 'before'], [3, 30, 'before'], [4, 40, 'activation'], [5, 50, 'after'], [6, 60, 'after']]);
  assert.equal(rows[0].cacheWrite, 4000);
  assert.ok(callTable(events).every((row) => row.phase === 'run'));
});

test('the call table reads PascalCase token keys and skips a usage event without tokens', () => {
  const rows = callTable([{ type: 'UsageRecorded', sequence: 1, data: { Tokens: { InputTokens: 5, OutputTokens: 6, CacheReadTokens: 7 } } }, { type: 'UsageRecorded', sequence: 2, data: {} }]);
  assert.equal(rows.length, 1);
  assert.deepEqual([rows[0].input, rows[0].output, rows[0].cacheRead, rows[0].cacheWrite], [5, 6, 7, 0]);
});

test('the activation verdict: a miss then a recovery is the expected Anthropic shape', () => {
  const rows = callTable([usage(1, 100, 0, 5000), usage(2, 50, 5000, 100), usage(3, 50, 5100, 100), usage(5, 50, 0, 5300), usage(6, 50, 5300, 60), usage(7, 50, 5360, 60)], { activationSequence: 4 });
  assert.deepEqual(activationVerdict(rows), { activation: 'miss', recovered: true, beforeStable: true, before: 3, after: 2 });
});

test('the activation verdict tells a partial hit and a full hit from a miss, and notices a call that does not recover', () => {
  const build = (activationRead, nextRead) => callTable([usage(1, 1, 0, 5000), usage(2, 1, 5000, 10), usage(4, 1, activationRead, 10), usage(5, 1, nextRead, 10)], { activationSequence: 3 });
  assert.equal(activationVerdict(build(1000, 5000)).activation, 'partial');
  assert.equal(activationVerdict(build(5000, 5000)).activation, 'hit');
  assert.equal(activationVerdict(build(0, 0)).recovered, false);
  assert.equal(activationVerdict(callTable([usage(1, 1, 0, 10)])).activation, 'none');
});

test('the later-turn verdict wants the first call of a restored-skill turn to read at least what the turn before it read last', () => {
  const previous = callTable([usage(1, 9, 0, 5000), usage(2, 9, 5000, 300)]);
  assert.deepEqual(laterTurnVerdict(callTable([usage(1, 9, 5300, 80), usage(2, 9, 5380, 80)]), previous), { calls: 2, firstCallReads: true, readsAtLeastPrevious: true, everyCallReads: true });
  // The old behaviour: the tool list changed at the start of the turn, so the whole prefix was written again.
  const miss = laterTurnVerdict(callTable([usage(1, 9, 0, 5400), usage(2, 9, 5400, 80)]), previous);
  assert.deepEqual([miss.firstCallReads, miss.readsAtLeastPrevious, miss.everyCallReads], [false, false, false]);
  assert.equal(laterTurnVerdict([], previous).firstCallReads, false);
});

test('the restored skills are read from the SkillRestored events, in either key case', () => {
  const events = [
    { type: 'SkillActivated', sequence: 2, data: {} },
    { type: 'SkillRestored', sequence: 3, data: { restored: [{ SkillKey: 'a.b', Version: 2, GrantedToolNames: ['generate_guid'], UnavailableToolNames: [] }], dropped: [{ skillKey: 'c.d', reason: 'version-changed' }] } }
  ];
  const [restored] = restoredSkills(events);
  assert.equal(restored.sequence, 3);
  assert.deepEqual(restored.restored[0].grantedToolNames, ['generate_guid']);
  assert.equal(restored.restored[0].skillKey, 'a.b');
  assert.deepEqual(restored.dropped, [{ skillKey: 'c.d', reason: 'version-changed' }]);
  assert.deepEqual(restoredSkills([{ type: 'SkillRestored', sequence: 1, data: null }]), [{ sequence: 1, restored: [], dropped: [] }]);
});

test('the control verdict wants a read from the second call on that never shrinks and grows', () => {
  const good = callTable([usage(1, 9, 0, 5000), usage(2, 9, 5000, 100), usage(3, 9, 5100, 100), usage(4, 9, 5200, 100)]);
  assert.deepEqual(controlVerdict(good), { calls: 4, everyCallReads: true, nonDecreasing: true, grows: true });
  const shrinking = callTable([usage(1, 9, 0, 5000), usage(2, 9, 5000, 100), usage(3, 9, 0, 5100)]);
  assert.equal(controlVerdict(shrinking).everyCallReads, false);
  assert.equal(controlVerdict(shrinking).nonDecreasing, false);
  assert.equal(controlVerdict(callTable([usage(1, 9, 0, 5000)])).everyCallReads, false);
});

test('cache reporting: a read or a write counts, the read share is a fraction of the whole prompt', () => {
  assert.equal(reportsCache(callTable([usage(1, 100, 0, 0)])), false);
  assert.equal(reportsCache(callTable([usage(1, 100, 0, 5)])), true);
  assert.equal(readShare({ input: 100, cacheRead: 300, cacheWrite: 100 }), 0.6);
  assert.equal(readShare({ input: 0, cacheRead: 0, cacheWrite: 0 }), 0);
});

test('the table is one markdown line per call under a header', () => {
  const lines = formatTable(callTable([usage(1, 100, 0, 5000)]), 'Title');
  assert.equal(lines.length, 4);
  assert.match(lines[3], /^\| 1 \| run \| 100 \| 10 \| 0 \| 5000 \| 0% \|$/);
});

test('a Prometheus counter is summed over its label sets, and an absent metric is null', () => {
  const text = ['# HELP lari_anthropic_thinking_blocks_dropped_total x', '# TYPE lari_anthropic_thinking_blocks_dropped_total counter', 'lari_anthropic_thinking_blocks_dropped_total{reason="binding_mismatch"} 2', 'lari_anthropic_thinking_blocks_dropped_total{reason="other"} 1', 'lari_other_total 9'].join('\n');
  assert.equal(readCounter(text, 'lari_anthropic_thinking_blocks_dropped_total'), 3);
  assert.equal(readCounter(text, 'lari_missing_total'), null);
  assert.equal(readCounter('lari_x_total 1.5e1', 'lari_x_total'), 15);
});

test('a GUID is found in a plain result or in a JSON wrapper', () => {
  const guid = '3f2504e0-4f89-11d3-9a0c-0305e82c3301';
  assert.equal(firstGuid(guid), guid);
  assert.equal(firstGuid({ value: `id ${guid.toUpperCase()}` }), guid.toUpperCase());
  assert.equal(firstGuid('no identifier here'), null);
});

test('the three mid-conversation scenarios are registered in the skills suite', () => {
  const ids = scenarios.map((scenario) => scenario.id);
  for (const id of ['skills.mid-conversation-tools', 'skills.mid-conversation-thinking', 'skills.mid-conversation-cache']) assert.ok(ids.includes(id), id);
  assert.equal(new Set(ids).size, ids.length, 'scenario ids are unique');
});
