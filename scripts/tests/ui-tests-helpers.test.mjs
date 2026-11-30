// Unit tests of the pure helpers of the real UI validation (scripts/ui-tests/lib): the rules that turn browser noise into failures, the
// geometry verdicts, the locale numbers, the lock, the scenario selection and the report. No browser, no host, no network.
import assert from 'node:assert/strict';
import { mkdtempSync, readFileSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { test } from 'node:test';
import { Collector } from '../ui-tests/lib/collector.mjs';
import { MIN_TAP_TARGET, VIEWPORTS, decimalSeparator, focusStayedInside, groupSeparator, isAllowed, isNoise, overflowsHorizontally, parseLocaleNumber, partitionEntries, smallTargets, typedNumber, unnamedControls } from '../ui-tests/lib/checks.mjs';
import { acquireLock, isAlive, releaseLock } from '../ui-tests/lib/lock.mjs';
import { renderMarkdown, writeUiReports } from '../ui-tests/lib/report.mjs';
import { selectScenarios } from '../ui-tests/lib/select.mjs';
import { playwrightCandidates } from '../ui-tests/lib/playwright.mjs';
import { tokenExpiry } from '../ui-tests/lib/session.mjs';

test('the phone viewport is 390 px wide and the tap target minimum is 44 px', () => {
  assert.equal(VIEWPORTS.mobile.width, 390);
  assert.ok(VIEWPORTS.desktop.width >= 1280);
  assert.equal(MIN_TAP_TARGET, 44);
});

test('an allow rule matches by text, by url and by status; every given part must match', () => {
  const entry = { text: 'Failed to load resource: 401', url: 'http://h/api/auth/login', status: 401 };
  assert.equal(isAllowed(entry, [/401/]), true);
  assert.equal(isAllowed(entry, [{ url: /\/api\/auth\/login/, text: /401/ }]), true);
  assert.equal(isAllowed(entry, [{ url: /\/api\/auth\/login/, text: /500/ }]), false);
  assert.equal(isAllowed(entry, [{ status: 401 }]), true);
  assert.equal(isAllowed(entry, [{ status: 500 }]), false);
  assert.equal(isAllowed(entry, []), false);
});

test('entries are split into failures and expected ones', () => {
  const { failures, expected } = partitionEntries([{ text: 'a 401' }, { text: 'TypeError: x' }], [/401/]);
  assert.deepEqual(failures.map((entry) => entry.text), ['TypeError: x']);
  assert.deepEqual(expected.map((entry) => entry.text), ['a 401']);
});

test('aborted requests and a closed page are noise, a real error is not', () => {
  assert.equal(isNoise('net::ERR_ABORTED'), true);
  assert.equal(isNoise('Target page, context or browser has been closed'), true);
  assert.equal(isNoise('Uncaught TypeError: cannot read'), false);
});

test('the collector fails a scenario on console errors, page errors and 5xx unless they were declared as expected', () => {
  const collector = new Collector();
  collector.console.push({ text: 'Failed to load resource: 401', url: 'http://h/api/auth/login' });
  collector.console.push({ text: 'boom', url: '' });
  collector.server.push({ text: 'GET 503', status: 503, url: 'http://h/api/x' });
  collector.pageErrors.push({ text: 'ReferenceError', url: '' });
  collector.allow('console', /401/, 'a wrong password answers 401');
  const verdict = collector.verdict();
  assert.deepEqual(verdict.failures.console.map((entry) => entry.text), ['boom']);
  assert.equal(verdict.expected.console.length, 1);
  assert.equal(verdict.failures.server.length, 1);
  assert.equal(verdict.failures.pageErrors.length, 1);
  assert.equal(collector.reasons[0].reason, 'a wrong password answers 401');
  collector.reset();
  assert.equal(collector.verdict().failures.console.length, 0);
});

test('horizontal overflow tolerates one pixel of rounding', () => {
  assert.equal(overflowsHorizontally({ scrollWidth: 390, clientWidth: 390 }), false);
  assert.equal(overflowsHorizontally({ scrollWidth: 391, clientWidth: 390 }), false);
  assert.equal(overflowsHorizontally({ scrollWidth: 412, clientWidth: 390 }), true);
});

test('tap targets under 44 px in either direction are reported', () => {
  const small = smallTargets([{ name: 'Send', width: 44, height: 44 }, { name: 'Close', width: 32, height: 44 }, { name: 'Row', width: 200, height: 43.4 }]);
  assert.deepEqual(small.map((target) => target.name), ['Close', 'Row']);
  assert.equal(smallTargets([{ name: 'Wide', width: 40, height: 40 }], 36).length, 0);
});

test('a control without an accessible name is reported, a hidden one is not', () => {
  const bad = unnamedControls([{ tag: 'button', name: 'Save' }, { tag: 'button', name: '  ' }, { tag: 'button', name: '', hidden: true }, { tag: 'a', name: undefined }]);
  assert.equal(bad.length, 2);
});

test('the decimal and group separators follow the locale and typed numbers use no grouping', () => {
  assert.equal(decimalSeparator('en-US'), '.');
  assert.equal(decimalSeparator('pt-BR'), ',');
  assert.equal(decimalSeparator('de-DE'), ',');
  assert.equal(groupSeparator('en-US'), ',');
  assert.equal(groupSeparator('pt-BR'), '.');
  assert.equal(typedNumber(1234.5, 'en-US'), '1234.50');
  assert.equal(typedNumber(1234.5, 'pt-BR'), '1234,50');
  assert.equal(typedNumber(12.5, 'pt-BR', { fraction: 1 }), '12,5');
});

test('numbers shown by the console are read back with the separators of the locale, around a currency symbol or a percent sign', () => {
  assert.equal(parseLocaleNumber('$1,234.50', 'en-US'), 1234.5);
  assert.equal(parseLocaleNumber('R$ 1.234,50', 'pt-BR'), 1234.5);
  assert.equal(parseLocaleNumber('80%', 'en-US'), 80);
  assert.equal(parseLocaleNumber('12,5', 'pt-BR'), 12.5);
  assert.ok(Number.isNaN(parseLocaleNumber('none', 'en-US')));
});

test('a focus order stays inside the dialog only when every step did', () => {
  assert.equal(focusStayedInside([{ insideDialog: true }, { insideDialog: true }]), true);
  assert.equal(focusStayedInside([{ insideDialog: true }, { insideDialog: false }]), false);
  assert.equal(focusStayedInside([]), false);
});

test('the expiry of a token is read from its payload, 0 when it cannot be read', () => {
  const payload = Buffer.from(JSON.stringify({ exp: 2_000_000_000 })).toString('base64url');
  assert.equal(tokenExpiry(`x.${payload}.y`), 2_000_000_000_000);
  assert.equal(tokenExpiry('not-a-token'), 0);
});

test('playwright is looked up in the override first, then next to the UI tests, the screenshot tooling and the repository', () => {
  const candidates = playwrightCandidates({ LARI_PLAYWRIGHT_DIR: join(tmpdir(), 'pw') });
  assert.equal(candidates.length, 4);
  assert.ok(candidates[0].endsWith('pw'));
  assert.ok(candidates[1].endsWith(join('scripts', 'ui-tests')));
  assert.ok(candidates[2].endsWith(join('scripts', 'screenshots')));
  assert.equal(playwrightCandidates({}).length, 3);
});

test('the run lock is taken, refused while a live process holds it, and taken over when the process is gone', () => {
  const dir = mkdtempSync(join(tmpdir(), 'lari-ui-lock-'));
  const file = join(dir, 'run.lock');
  try {
    assert.equal(acquireLock(file, { pid: 111, alive: () => true }).held, true);
    const refused = acquireLock(file, { pid: 222, alive: (pid) => pid === 111 });
    assert.equal(refused.held, false);
    assert.equal(refused.pid, 111);
    assert.equal(acquireLock(file, { pid: 222, alive: () => false }).held, true, 'a dead holder is stale');
    assert.equal(acquireLock(file, { pid: 222, alive: () => true }).held, true, 'the same process may re-take its own lock');
    releaseLock(file);
    assert.equal(acquireLock(file, { pid: 333, alive: () => true }).held, true);
  } finally {
    rmSync(dir, { recursive: true, force: true });
  }
  assert.equal(isAlive(process.pid), true);
  assert.equal(isAlive(-1), false);
});

test('--scenario selects the named scenarios of the loaded suites and reports unknown ids', () => {
  const modules = [{ suite: 'auth', scenarios: [{ id: 'ui.auth.a' }, { id: 'ui.auth.b' }] }, { suite: 'chat', scenarios: [{ id: 'ui.chat.c' }] }];
  assert.equal(selectScenarios(modules, undefined).selected.length, 3);
  const some = selectScenarios(modules, 'ui.auth.b, ui.chat.c, ui.nope.x');
  assert.deepEqual(some.selected.map(({ def }) => def.id), ['ui.auth.b', 'ui.chat.c']);
  assert.deepEqual(some.unknown, ['ui.nope.x']);
});

const RESULTS = [
  { id: 'ui.auth.sign-in-valid', suite: 'auth', title: 'Valid', status: 'passed', durationMs: 1200, checks: [{ name: 'signed in', status: 'passed' }, { name: 'a | b', status: 'passed' }], evidence: { message: ['x'] }, usage: { tokens: 0, cost: 0, runs: 0 }, notes: ['Known: the Redis card is red'], known: ['the Redis card is red'], artifacts: [] },
  { id: 'ui.chat.stop', suite: 'chat', title: 'Stop', status: 'failed', reason: 'the run kept going', durationMs: 5000, checks: [{ name: 'stopped', status: 'failed', detail: 'still running' }], evidence: {}, usage: { tokens: 0, cost: 0, runs: 1 }, notes: [], known: [], artifacts: ['screenshots/ui.chat.stop.png', 'traces/ui.chat.stop.zip'] },
  { id: 'ui.admin.access-profiles', suite: 'access', title: 'Profiles', status: 'skipped', reason: 'the screen does not exist yet', durationMs: 1, checks: [], evidence: {}, usage: { tokens: 0, cost: 0, runs: 0 }, notes: [], known: [], artifacts: [] }
];
const HEADER = { url: 'http://web', api: 'http://api', tenant: 'default', startedAt: '2026-01-01T00:00:00Z', provider: 'anthropic', model: 'm', headed: false, locale: 'en-US', suites: ['auth', 'chat'] };

test('the Markdown report lists the totals, one row per scenario, the failed checks with their artifacts and the known states', () => {
  const text = renderMarkdown(HEADER, RESULTS, { known: ['the Redis card is red'], findings: ['a finding'] });
  assert.match(text, /\*\*1 passed, 1 failed, 1 skipped, 0 requires-real-provider\*\* \(3 scenarios\)/);
  assert.match(text, /\| ui\.chat\.stop \| failed \| 5\.0 s \|/);
  assert.match(text, /screenshots\/ui\.chat\.stop\.png/);
  assert.match(text, /## Known states/);
  assert.match(text, /## Findings/);
  assert.doesNotMatch(text, /\| a \| b \|/, 'a pipe inside a cell does not break the table');
});

test('the reports are written as Markdown and JSON, and a secret never reaches them', async () => {
  const { redactor } = await import('../real-tests/lib/util.mjs');
  redactor.add('S3cret-Value-For-Test');
  const dir = mkdtempSync(join(tmpdir(), 'lari-ui-report-'));
  try {
    const leaky = [{ ...RESULTS[0], notes: ['typed S3cret-Value-For-Test into the field'] }];
    const paths = writeUiReports(dir, HEADER, leaky, { findings: [] });
    const markdown = readFileSync(paths.markdown, 'utf8');
    const json = JSON.parse(readFileSync(paths.json, 'utf8'));
    assert.doesNotMatch(markdown, /S3cret-Value-For-Test/);
    assert.equal(json.totals.passed, 1);
    assert.deepEqual(json.known, ['the Redis card is red']);
    assert.equal(json.scenarios[0].id, 'ui.auth.sign-in-valid');
  } finally {
    rmSync(dir, { recursive: true, force: true });
  }
});
