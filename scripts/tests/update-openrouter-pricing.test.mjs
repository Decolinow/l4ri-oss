// Contract test for scripts/update-openrouter-pricing.mjs. Offline: it feeds a saved response through --input.
//   node --test scripts/tests/update-openrouter-pricing.test.mjs
import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import test from 'node:test';
import { fileURLToPath } from 'node:url';

const here = path.dirname(fileURLToPath(import.meta.url));
const script = path.resolve(here, '..', 'update-openrouter-pricing.mjs');
const fixture = path.join(here, 'fixtures', 'openrouter-models.json');

function run(output, ...extra) {
  const result = spawnSync(process.execPath, [script, '--input', fixture, '--output', output, ...extra], { encoding: 'utf8' });
  return result;
}

function temp() {
  return path.join(fs.mkdtempSync(path.join(os.tmpdir(), 'or-pricing-')), 'openrouter.json');
}

test('the same input and date produce byte-identical output', () => {
  const a = temp();
  const b = temp();
  assert.equal(run(a, '--as-of', '2026-11-24').status, 0);
  assert.equal(run(b, '--as-of', '2026-11-24').status, 0);
  assert.equal(fs.readFileSync(a, 'utf8'), fs.readFileSync(b, 'utf8'));
});

test('only the asOf dates change between two dates', () => {
  const a = temp();
  const b = temp();
  run(a, '--as-of', '2026-11-24');
  run(b, '--as-of', '2026-12-01');
  const first = JSON.parse(fs.readFileSync(a, 'utf8'));
  const second = JSON.parse(fs.readFileSync(b, 'utf8'));
  assert.equal(first.asOf, '2026-11-24');
  assert.equal(second.asOf, '2026-12-01');
  const unverified = second.entries.filter((entry) => entry.status === 'unverified');
  assert.ok(unverified.length > 0);
  assert.ok(unverified.every((entry) => entry.asOf === '2026-12-01'));
  second.asOf = first.asOf;
  for (const entry of unverified) entry.asOf = '2026-11-24';
  assert.deepEqual(first, second);
});

test('entries are sorted, de-duplicated and mapped per 1M tokens', () => {
  const out = temp();
  run(out, '--as-of', '2026-11-24');
  const catalog = JSON.parse(fs.readFileSync(out, 'utf8'));
  assert.deepEqual(catalog.entries.map((entry) => entry.id), [
    'alpha/chat-a:free', 'alpha/embed-a', 'media/video-m', 'openrouter/auto', 'zeta/chat-b',
  ]);
  const chat = catalog.entries.find((entry) => entry.id === 'zeta/chat-b');
  assert.equal(chat.displayName, 'Zeta: Chat B');
  assert.deepEqual(chat.prices, {
    per_1m_input_tokens: 3,
    per_1m_output_tokens: 15,
    per_1m_cache_read_tokens: 0.3,
    per_1m_cache_write_tokens: 3.75,
    per_1m_cache_write_1h_tokens: 6,
  });
  assert.deepEqual(chat.tiers, [{ minimumPromptTokens: 200000, prices: { per_1m_input_tokens: 6, per_1m_output_tokens: 22.5, per_1m_cache_read_tokens: 0.6 } }]);
  assert.equal(catalog.entries.find((entry) => entry.id === 'alpha/embed-a').prices.per_1m_input_tokens, 0.02);
});

test('free models are explicit and unknown or variable prices are never zero', () => {
  const out = temp();
  run(out, '--as-of', '2026-11-24');
  const byId = Object.fromEntries(JSON.parse(fs.readFileSync(out, 'utf8')).entries.map((entry) => [entry.id, entry]));
  assert.equal(byId['alpha/chat-a:free'].free, true);
  assert.equal(byId['alpha/chat-a:free'].status, 'verified');
  assert.equal(byId['openrouter/auto'].status, 'unverified');
  assert.deepEqual(byId['openrouter/auto'].prices, {});
  assert.equal(byId['media/video-m'].status, 'unverified');
  assert.deepEqual(byId['media/video-m'].prices, {});
  assert.equal(byId['media/video-m'].free, undefined);
});

test('--check exits 0 for an up to date file and 1 after a change', () => {
  const out = temp();
  run(out, '--as-of', '2026-11-24');
  assert.equal(run(out, '--as-of', '2026-12-01', '--check').status, 0);
  const catalog = JSON.parse(fs.readFileSync(out, 'utf8'));
  catalog.entries[1].prices.per_1m_input_tokens = 99;
  fs.writeFileSync(out, JSON.stringify(catalog));
  assert.equal(run(out, '--check').status, 1);
});

test('an empty response never overwrites the catalog', () => {
  const empty = path.join(fs.mkdtempSync(path.join(os.tmpdir(), 'or-empty-')), 'empty.json');
  fs.writeFileSync(empty, '{"data":[]}');
  const out = temp();
  fs.writeFileSync(out, 'keep');
  const result = spawnSync(process.execPath, [script, '--input', empty, '--output', out], { encoding: 'utf8' });
  assert.notEqual(result.status, 0);
  assert.equal(fs.readFileSync(out, 'utf8'), 'keep');
});
