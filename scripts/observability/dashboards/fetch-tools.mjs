#!/usr/bin/env node
// Installs the pinned jsonnet and jsonnet-bundler of tools.json into scripts/observability/dashboards/.tools/ (ignored by git).
//
//   node scripts/observability/dashboards/fetch-tools.mjs                       download, verify the sha256 of tools.json, install
//   node scripts/observability/dashboards/fetch-tools.mjs --record-checksums    download and write the sha256 values into tools.json
//
// Nothing here runs by itself: CI and the tests only use a jsonnet that is already on the machine. A tool whose sha256 is still null
// is refused, and tools.json has no checksum yet: the first run must be --record-checksums (on a machine you trust; it records the
// platform it runs on), then review the diff of tools.json and commit it. Other platforms record theirs when someone runs it there.
import { spawnSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { chmodSync, mkdirSync, mkdtempSync, readFileSync, renameSync, rmSync, writeFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';

const here = dirname(fileURLToPath(import.meta.url));
const toolsPath = join(here, 'tools.json');
const tools = JSON.parse(readFileSync(toolsPath, 'utf8'));
const record = process.argv.includes('--record-checksums');
const platform = `${process.platform}-${process.arch}`;
const exe = process.platform === 'win32' ? '.exe' : '';
const target = join(here, '.tools');

async function download(url) {
  const response = await fetch(url, { redirect: 'follow' });
  if (!response.ok) throw new Error(`${url}: HTTP ${response.status}`);
  return Buffer.from(await response.arrayBuffer());
}

async function fetchTool(name, asset, install) {
  if (!asset) throw new Error(`${name}: no asset for ${platform} in tools.json`);
  const bytes = await download(asset.url);
  const sha256 = createHash('sha256').update(bytes).digest('hex');
  if (record) {
    asset.sha256 = sha256;
    console.log(`${name} ${platform}: sha256 ${sha256} (${bytes.length} bytes)`);
    return;
  }
  if (!asset.sha256) throw new Error(`${name}: the sha256 for ${platform} is not recorded in tools.json; run with --record-checksums once and commit the result`);
  if (asset.sha256 !== sha256) throw new Error(`${name}: sha256 mismatch for ${asset.url}: expected ${asset.sha256}, got ${sha256}`);
  install(bytes);
  console.log(`${name} installed in ${target}`);
}

mkdirSync(target, { recursive: true });
const jsonnet = tools.jsonnet.assets[platform];
await fetchTool('jsonnet', jsonnet, (bytes) => {
  const work = mkdtempSync(join(target, 'unpack-'));
  const archive = join(work, 'jsonnet.tar.gz');
  writeFileSync(archive, bytes);
  const unpack = spawnSync('tar', ['-xzf', archive, '-C', work], { encoding: 'utf8' });
  if (unpack.status !== 0) throw new Error(`tar failed: ${unpack.stderr}`);
  renameSync(join(work, `jsonnet${exe}`), join(target, `jsonnet${exe}`));
  rmSync(work, { recursive: true, force: true });
  if (!exe) chmodSync(join(target, 'jsonnet'), 0o755);
});
const jb = tools['jsonnet-bundler'].assets[platform];
await fetchTool('jsonnet-bundler', jb, (bytes) => {
  writeFileSync(join(target, `jb${exe}`), bytes);
  if (!exe) chmodSync(join(target, 'jb'), 0o755);
});
if (record) {
  writeFileSync(toolsPath, `${JSON.stringify(tools, null, 2)}\n`);
  console.log('tools.json updated: review and commit it.');
}
