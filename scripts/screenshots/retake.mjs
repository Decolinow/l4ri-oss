// One command to retake the whole screenshot gallery: node scripts/screenshots/retake.mjs [--no-copy] [--only <scene...>] [--out <dir>]
//   1. takes every scene (pages, then the real chat runs, then the conversation scenes, then Grafana) into a temporary folder,
//   2. copies the images to docs/screenshots/ui under the gallery numbers (skipped with --no-copy),
//   3. regenerates docs/frontend/screenshots.md and runs the documentation checks.
// Environment: LARI_URL and LARI_API (defaults http://localhost:3000 and http://localhost:8080, the community stack), the administrator in LARI_ADMIN_USER /
// LARI_ADMIN_PASSWORD or LARI_TEST_USER / LARI_TEST_PASSWORD (and LARI_STAFF_PASSWORD or LARI_TEST_PASSWORD2), optionally LARI_MASK, CHROME_PATH. The Grafana scenes read
// the admin password from GRAFANA_ADMIN_PASSWORD or, when unset, from the state file of the local stack (never printed). Nothing is committed.
import { spawnSync } from 'node:child_process'; import fs from 'node:fs'; import os from 'node:os'; import path from 'node:path'; import { fileURLToPath } from 'node:url';
const here = path.dirname(fileURLToPath(import.meta.url)); const root = path.resolve(here, '../..');
const args = process.argv.slice(2); const flag = (n) => args.includes(n);
const val = (n) => { const i = args.indexOf(n); return i >= 0 ? args[i + 1] : undefined; };
const only = args.includes('--only') ? args.slice(args.indexOf('--only') + 1).filter((a) => !a.startsWith('--')) : [];
const out = val('--out') || fs.mkdtempSync(path.join(os.tmpdir(), 'lari-shots-'));
const env = { ...process.env, LARI_URL: process.env.LARI_URL || 'http://localhost:3000', LARI_API: process.env.LARI_API || 'http://localhost:8080', OUT_DIR: out };
const run = (cmd, a, opts = {}) => { const r = spawnSync(cmd, a, { stdio: 'inherit', env, shell: false, ...opts }); if (r.status !== 0) { console.error(`${cmd} ${a.join(' ')} exited with ${r.status}`); return false; } return true; };
const node = process.execPath;
if (!fs.existsSync(path.join(here, 'node_modules', 'playwright-core'))) {
  console.log('installing playwright-core and sharp next to the scripts (not saved)');
  if (!run(process.platform === 'win32' ? 'npm.cmd' : 'npm', ['install', '--no-save', '--prefix', here, 'playwright-core', 'sharp'], { shell: process.platform === 'win32' })) process.exit(1);
}
console.log('images go to', out);
// --live-data: the realistic data of the pictures is made before the capture and removed after it (live-fixtures.mjs: people, access profiles, conversations, budgets;
// live-memories.mjs: the memories of the Graph scenes and, at the end, one failed extraction job for the "need attention" list, which is retried again)
const live = flag('--live-data'); const mine = (f, ...a) => run(node, [path.join(here, f), ...a], { cwd: here });
if (live) { mine('live-fixtures.mjs', 'up'); mine('live-memories.mjs', 'up'); }
let captured = run(node, [path.join(here, 'capture.mjs'), ...only], { cwd: here });
if (live) {
  if (only.length === 0 || only.some((n) => 'memory-graph-failed-jobs'.startsWith(n))) {
    if (mine('live-memories.mjs', 'failing')) captured = run(node, [path.join(here, 'capture.mjs'), 'memory-graph-failed-jobs'], { cwd: here }) && captured;
    mine('live-memories.mjs', 'recover');
  }
  mine('live-memories.mjs', 'down'); mine('live-fixtures.mjs', 'down');
}
try { fs.rmSync(path.join(out, '.tokens.json'), { force: true }); } catch { /* a sign-in token never stays on disk */ }
if (flag('--no-copy')) { console.log('--no-copy: review the images in', out); process.exit(captured ? 0 : 1); }
if (!captured) console.log('Some scenes failed: the images that were taken are copied anyway, the others keep their earlier file.');
let ok = run(node, [path.join(here, 'copy-out.mjs'), out, root], { cwd: here });
ok = run(node, [path.join(here, 'gen-gallery.mjs'), root], { cwd: here }) && ok;
for (const c of ['check-doc-links.mjs', 'check-doc-claims.mjs']) ok = run(node, [path.join(root, 'scripts', c)], { cwd: root }) && ok;
console.log(ok && captured ? 'done: review the images (personal data, clipped columns, loaders, theme) before committing' : 'finished with errors');
process.exit(ok && captured ? 0 : 1);
