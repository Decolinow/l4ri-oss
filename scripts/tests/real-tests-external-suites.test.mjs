// OC-1: the runner and the coverage map load suites and routes from a folder of another repository. No host, no network.
import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join, resolve } from 'node:path';
import { after, test } from 'node:test';
import { fileURLToPath } from 'node:url';

const root = resolve(dirname(fileURLToPath(import.meta.url)), '..', '..');
const run = (script, args, env = {}) => spawnSync(process.execPath, [join(root, 'scripts', 'real-tests', script), ...args], { encoding: 'utf8', env: { ...process.env, LARI_REAL_TESTS_SCENARIOS_DIR: '', ...env } });
const folders = [];
after(() => folders.forEach((folder) => rmSync(folder, { recursive: true, force: true })));
const folder = (files) => {
  const directory = mkdtempSync(join(tmpdir(), 'lari-ext-'));
  folders.push(directory);
  for (const [name, text] of Object.entries(files)) writeFileSync(join(directory, name), text);
  return directory;
};
const suite = (name, id, path) => `export const suite = '${name}';\nexport const scenarios = [{ id: '${id}', title: 'External ${name}', async run(t, ctx) { await ctx.client.get('${path}'); } }];\n`;

test('--scenarios-dir adds the folder suites to --list and --suite, and it is repeatable', () => {
  const first = folder({ 'ent-access.mjs': suite('ent-access', 'ent-access.one', '/api/ext/one'), 'helper.test.mjs': 'throw new Error("a test file is not a suite");', '_shared.mjs': 'throw new Error("an underscore file is not a suite");' });
  const second = folder({ 'ent-crm.mjs': suite('ent-crm', 'ent-crm.one', '/api/ext/two') });
  const result = run('run.mjs', ['--scenarios-dir', first, '--scenarios-dir', second, '--suite', 'ent-access,ent-crm', '--list']);
  assert.equal(result.status, 0, result.stderr);
  assert.match(result.stdout, /ent-access\.one/);
  assert.match(result.stdout, /ent-crm\.one/);
  const all = run('run.mjs', ['--list'], { LARI_REAL_TESTS_SCENARIOS_DIR: second });
  assert.match(all.stdout, /ent-crm\.one/);
  assert.match(all.stdout, /smoke\.login/);
});

test('a folder suite may not take the name of a built-in suite, and a missing folder is a usage error', () => {
  const clash = run('run.mjs', ['--scenarios-dir', folder({ 'smoke.mjs': suite('smoke', 'x.y', '/api/x') }), '--list']);
  assert.equal(clash.status, 2);
  assert.match(clash.stderr, /smoke/);
  const missing = run('run.mjs', ['--scenarios-dir', join(tmpdir(), 'lari-no-such-folder'), '--list']);
  assert.equal(missing.status, 2);
  assert.match(missing.stderr, /lari-no-such-folder/);
});

test('the coverage map counts external routes against external scenarios', () => {
  const scenarios = folder({ 'ent-access.mjs': suite('ent-access', 'ent-access.one', '/api/ext/one') });
  const docs = folder({ 'api.md': '| Method | Route |\n| --- | --- |\n| `GET` | `/api/ext/one` |\n| `GET` | `/api/ext/never` |\n' });
  const result = run('coverage-map.mjs', ['--json', '--scenarios-dir', scenarios, '--api-doc', join(docs, 'api.md')]);
  assert.equal(result.status, 0, result.stderr);
  const routes = Object.fromEntries(JSON.parse(result.stdout).routes.map((route) => [route.route, route]));
  assert.deepEqual(routes['GET /api/ext/one'].called, ['ent-access']);
  assert.equal(routes['GET /api/ext/never'].status, 'not covered');
});
