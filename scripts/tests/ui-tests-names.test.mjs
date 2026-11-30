// The naming rules of the real UI validation (the same spirit as real-tests-names.test.mjs): every object a UI scenario creates has a stable name
// with the prefix `lari-ui-tmp-` (no timestamp, no random part), the scenario ids follow `ui.<area>.<name>`, and the UI tests never create or
// delete the objects of the API harness (`lari-demo-...`).
import assert from 'node:assert/strict';
import { readFileSync, readdirSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';
import { TMP_PREFIX } from '../real-tests/lib/fixture-core.mjs';
import { isTmpName } from '../real-tests/lib/fixtures.mjs';
import { UI_TMP_IDENT_PREFIX, UI_TMP_PREFIX, chatPrompt, isUiTmpName, uiTmpIdent, uiTmpName } from '../ui-tests/lib/names.mjs';
import { SUITES } from '../ui-tests/run.mjs';

const here = dirname(fileURLToPath(import.meta.url));
const scenarioDir = join(here, '..', 'ui-tests', 'scenarios');
const files = readdirSync(scenarioDir).filter((file) => file.endsWith('.mjs'));
const sources = files.map((file) => ({ file, text: readFileSync(join(scenarioDir, file), 'utf8') }));

async function allScenarios() {
  const list = [];
  for (const file of files) {
    const module = await import(`../ui-tests/scenarios/${file}`);
    for (const scenario of module.scenarios) list.push({ file, scenario });
  }
  return list;
}

test('a transient name is the prefix and a slug, the same on every run', () => {
  assert.equal(uiTmpName('budget-agent'), `${UI_TMP_PREFIX}budget-agent`);
  assert.equal(uiTmpName('budget-agent'), uiTmpName('budget-agent'));
  assert.equal(uiTmpIdent('my-placeholder'), `${UI_TMP_IDENT_PREFIX}my_placeholder`);
  assert.equal(chatPrompt('chat-send', 'say pong'), 'lari-ui-tmp-chat-send: say pong');
});

test('a slug is lowercase words joined by hyphens: no timestamp separators, spaces, uppercase or empty parts', () => {
  for (const bad of ['', 'Upper', 'two  spaces', 'a_b', '-lead', 'trail-', 'a--b', 'a:b']) assert.throws(() => uiTmpName(bad), /valid name part/, bad);
});

test('the UI prefix is recognised and kept apart from the prefix of the API harness', () => {
  assert.equal(isUiTmpName('lari-ui-tmp-x'), true);
  assert.equal(isUiTmpName('lari_ui_tmp_x'), true);
  assert.equal(isUiTmpName('lari-demo-tmp-x'), false);
  assert.equal(isUiTmpName('lari-ui-x'), false);
  assert.equal(isUiTmpName(undefined), false);
  assert.equal(isTmpName('lari-ui-tmp-x'), false, 'the API harness sweep does not touch UI objects');
  assert.equal(isUiTmpName(`${TMP_PREFIX}x`), false, 'the UI sweep does not touch API harness objects');
});

test('scenario ids are unique, follow ui.<area>.<name>, and every scenario has a title and the screens it covers', async () => {
  const seen = new Set();
  for (const { file, scenario } of await allScenarios()) {
    assert.match(scenario.id, /^ui\.[a-z0-9]+\.[a-z0-9]+(?:-[a-z0-9]+)*$/, `${file}: ${scenario.id}`);
    assert.ok(!seen.has(scenario.id), `${scenario.id} is declared twice`);
    seen.add(scenario.id);
    assert.ok(scenario.title && scenario.title.length > 20, `${scenario.id} needs a descriptive title`);
    assert.ok(Array.isArray(scenario.routes) && scenario.routes.length > 0, `${scenario.id} declares the routes it covers (see the coverage map)`);
    assert.ok(typeof scenario.run === 'function' || scenario.pending, `${scenario.id} has a run function or a pending reason`);
  }
  assert.ok(seen.size >= 30, `${seen.size} scenarios`);
});

test('every suite of the runner has a scenario file and every scenario file belongs to a suite', async () => {
  const fileOf = {};
  for (const suite of SUITES) assert.ok(files.includes(`${fileOf[suite] ?? suite}.mjs`), `no file for the suite ${suite}`);
  for (const file of files) assert.ok(SUITES.some((suite) => (fileOf[suite] ?? suite) === file.replace(/\.mjs$/, '')), `${file} is not a suite`);
});

test('no scenario builds an object name from the clock or a random value, or creates a name outside the UI prefix', () => {
  for (const { file, text } of sources) {
    assert.doesNotMatch(text, /\b(?:name|title|key|userName|tenantId|id)\s*:\s*[^,}\n]*(?:Date\.now|randomUUID|Math\.random|ctx\.stamp|new Date)/, `${file} puts a timestamp or a random value in an object name`);
    assert.doesNotMatch(text, /['"`]lari-demo-(?!tmp-)/, `${file} names a base-data object of the API harness literally: use the fixtures`);
    assert.doesNotMatch(text, /['"`]lari-demo-tmp-/, `${file} uses the API harness prefix: UI objects are lari-ui-tmp-`);
    for (const literal of text.matchAll(/['"`](lari[-_]ui[-_][a-z0-9_-]*)/g)) assert.match(literal[1], /^lari[-_]ui[-_]tmp[-_]/, `${file}: '${literal[1]}' is not under the transient prefix`);
  }
});

test('the scenarios that start a model run reserve it with the cost guard and use the minimal or ops agent', () => {
  for (const { file, text } of sources) {
    if (/\bsendMessage\(|\bsendFromComposer\(/.test(text)) assert.match(text, /reserveModelRun\(/, `${file} sends chat messages without asking the cost guard`);
    // An agent made for a screen that never runs a model (a budget scope) is fine; a scenario that chats uses the base agents.
    if (/\bsendMessage\(/.test(text)) assert.doesNotMatch(text, /ctx\.createAgent\(/, `${file} creates a model agent: use the base agents (useFixture)`);
  }
});

test('a scenario never writes a credential: no password literal, token or key in the sources', () => {
  for (const { file, text } of sources) {
    assert.doesNotMatch(text, /password\s*[:=]\s*['"`][^'"`$\s{]{6,}['"`]/i, `${file} has a password literal`);
    assert.doesNotMatch(text, /\bsk-[A-Za-z0-9]{16,}|eyJ[A-Za-z0-9_-]{20,}\./, `${file} has a token or key`);
  }
});
