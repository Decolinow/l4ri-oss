// The names of the real-test base data never reach a picture (scripts/screenshots/display-names.mjs), and the usage history data
// (live-usage-data.mjs) describes a believable company: the longer real name wins over its prefix, the fixture markers are removed, nothing marks a test.
import test from 'node:test';
import assert from 'node:assert/strict';
import { maskNames, nameMasks, DISPLAY_NAMES } from '../screenshots/display-names.mjs';
import { USAGE_TENANT, USAGE_PEOPLE, USAGE_AGENTS, USAGE_DOCS, USAGE_QUESTIONS } from '../screenshots/live-usage-data.mjs';

const TEST_MARKER = /lari-demo|lari_demo|tmp|fixture|test round|real tests/i;

test('the longer real name is replaced before its prefix', () => {
  assert.equal(maskNames('lari-demo-docs-assistant-anthropic'), 'Claude Docs Assistant');
  assert.equal(maskNames('lari-demo-docs-assistant'), 'Docs Assistant');
  assert.equal(maskNames('lari-demo-docs'), 'Product Docs');
  const lengths = nameMasks().map(([a]) => a.length);
  assert.deepEqual(lengths, [...lengths].sort((a, b) => b - a));
});

test('fixture markers disappear and the bare tag becomes a plain one', () => {
  assert.equal(maskNames('Lari Docs Support Desk. [fixture:a88ec1380c43]'), 'Lari Docs Support Desk.');
  assert.equal(maskNames('fixture:a88ec1380c43'), 'catalog');
  assert.equal(maskNames('lari-demo'), 'support');
  assert.equal(maskNames('lari-demo-tmp-ms-lab'), 'lari-demo-tmp-ms-lab');
});

test('no shown name carries a test marker and the real names are unique', () => {
  for (const [real, shown] of DISPLAY_NAMES) assert.doesNotMatch(shown, TEST_MARKER, shown);
  assert.equal(new Set(DISPLAY_NAMES.map(([a]) => a)).size, DISPLAY_NAMES.length);
});

test('the usage history is a believable company on the reserved domain', () => {
  assert.match(USAGE_TENANT.id, /^[a-z0-9-]+$/);
  for (const p of USAGE_PEOPLE) { assert.match(p.email, /@northwind\.example\.test$/); assert.doesNotMatch(`${p.userName} ${p.displayName}`, TEST_MARKER); }
  for (const a of Object.values(USAGE_AGENTS)) assert.doesNotMatch(`${a.name} ${a.description} ${a.systemPrompt}`, TEST_MARKER, a.name);
  for (const d of USAGE_DOCS) assert.doesNotMatch(`${d.title} ${d.content}`, TEST_MARKER, d.title);
  const keys = new Set(Object.keys(USAGE_AGENTS));
  assert.ok(USAGE_QUESTIONS.length >= 30);
  for (const q of USAGE_QUESTIONS) { assert.ok(keys.has(q.agent), q.agent); assert.doesNotMatch(q.text, TEST_MARKER); }
});

// The masked output of the fixtures: whatever name, tag or description the real-test base data uses, the text a picture shows carries no `lari-demo`,
// `lari_demo` or `fixture:` string (the transient `lari-demo-tmp-` names are never photographed and stay as they are, see the test above).
const LEAK = /lari[-_]demo|fixture:/i;

test('the masked names, tags and descriptions of the base data never keep a lari-demo or fixture: string', async () => {
  const { NAMES } = await import('../real-tests/fixtures/manifest.mjs');
  const names = Object.values(NAMES).filter((value) => typeof value === 'string');
  for (const provider of ['anthropic', 'google-gemini', 'openrouter']) names.push(NAMES.docsAssistantFor(provider));
  names.push(`${NAMES.collection}-full`);
  for (const name of names) assert.doesNotMatch(maskNames(name), LEAK, name);
  for (const text of ['fixture:0123456789ab', 'Stable text. [fixture:0123456789ab]', 'lari-demo', 'about lari-demo and fixture:aaaaaaaaaaaa together', 'lari-demo-docs-assistant-anthropic [fixture:0123456789ab]', 'lari-ab12-lari-demo-docs-0123456789abcdef0123456789abcdef']) {
    assert.doesNotMatch(maskNames(text), LEAK, text);
  }
});

test('every lari-demo name the fixture manifest and the live fixture data mention has a display name', async () => {
  const { readFileSync } = await import('node:fs');
  const here = new URL('.', import.meta.url);
  const sources = ['../real-tests/fixtures/manifest.mjs', '../screenshots/live-fixtures-data.mjs'].map((file) => readFileSync(new URL(file, here), 'utf8'));
  const mentioned = new Set(sources.flatMap((text) => text.match(/lari[-_]demo[-_][a-z0-9_-]*[a-z0-9]/g) ?? []).filter((name) => !/lari[-_]demo[-_]tmp/.test(name)));
  assert.ok(mentioned.size >= 3, [...mentioned].join(', '));
  const unmasked = [...mentioned].filter((name) => LEAK.test(maskNames(name)));
  assert.deepEqual(unmasked, [], 'add the name to DISPLAY_NAMES (scripts/screenshots/display-names.mjs)');
});
