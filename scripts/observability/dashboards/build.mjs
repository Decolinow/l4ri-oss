#!/usr/bin/env node
// Builds the Grafana dashboards from the jsonnet sources.
//
//   node scripts/observability/dashboards/build.mjs --write            regenerate helm/l4ri-app/files/observability/grafana/dashboards/*.json
//   node scripts/observability/dashboards/build.mjs --check            fail when a committed file differs from a fresh build (the golden check)
//   node scripts/observability/dashboards/build.mjs --list-skipped     print the panels that are not generated yet and what they wait for (no jsonnet needed)
//   options: --sources lari-api,cadvisor,prometheus,recording-rules,kubelet,qdrant,kube-state-metrics,mongodb-exporter   scrape sources of the target install
//            --include-planned   also build the panels whose metric does not exist yet (documentation and tests, never committed)
//            --out <dir>         write to or compare with another directory
//
// jsonnet (go-jsonnet) and jsonnet-bundler are pinned in tools.json. They are found in this order: $JSONNET / $JB, .tools/, PATH.
// Install them with `node scripts/observability/dashboards/fetch-tools.mjs`. A jsonnet of another version is refused, because the
// output format (number printing, key order) is part of the committed files.
import { spawnSync } from 'node:child_process';
import { existsSync, mkdirSync, readFileSync, readdirSync, rmSync, writeFileSync } from 'node:fs';
import { delimiter, dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { dashboardDirectory } from './check-metrics.mjs';
import { expectedPanels, defaultSources } from './lib/gating.mjs';
import { loadAllSpecs } from './lib/load-spec.mjs';
import { loadInventory } from './lib/promql.mjs';

const here = dirname(fileURLToPath(import.meta.url));
const repoRoot = join(here, '..', '..', '..');
const exe = process.platform === 'win32' ? '.exe' : '';

export const tools = JSON.parse(readFileSync(join(here, 'tools.json'), 'utf8'));

function findTool(name, envName) {
  const candidates = [];
  if (process.env[envName]) candidates.push(process.env[envName]);
  candidates.push(join(here, '.tools', `${name}${exe}`));
  for (const directory of (process.env.PATH ?? '').split(delimiter)) if (directory) candidates.push(join(directory, `${name}${exe}`));
  return candidates.find((path) => existsSync(path)) ?? null;
}

export const findJsonnet = () => findTool('jsonnet', 'JSONNET');
export const findJb = () => findTool('jb', 'JB');

export function jsonnetVersion(path) {
  const result = spawnSync(path, ['--version'], { encoding: 'utf8' });
  return `${result.stdout ?? ''}${result.stderr ?? ''}`.trim().split('\n')[0];
}

/** major.minor of the chart, written into the lari-set tag of every dashboard. */
export function chartSet() {
  const chart = readFileSync(join(repoRoot, 'helm', 'l4ri-app', 'Chart.yaml'), 'utf8');
  const match = /^version:\s*(\d+)\.(\d+)/m.exec(chart);
  if (!match) throw new Error('Chart.yaml has no version');
  return `${match[1]}.${match[2]}`;
}

export function sourceFiles() {
  return readdirSync(join(here, 'src')).filter((name) => name.endsWith('.jsonnet')).sort();
}

/** Runs jsonnet over every main file. Returns Map<uid, text>. Throws with the jsonnet error text on failure. */
export function buildAll({ jsonnet, sources = defaultSources(), includePlanned = false } = {}) {
  const path = jsonnet ?? findJsonnet();
  if (!path) throw new Error('jsonnet was not found (set JSONNET, run fetch-tools.mjs, or put it on PATH)');
  const version = jsonnetVersion(path);
  if (!version.includes(tools.jsonnet.version)) {
    throw new Error(`jsonnet ${tools.jsonnet.version} is pinned in tools.json but ${path} reports "${version}"`);
  }
  const libraryPaths = ['-J', join(here, 'lib'), '-J', here];
  const manifest = JSON.parse(readFileSync(join(here, 'jsonnetfile.json'), 'utf8'));
  if (manifest.dependencies.length > 0) {
    const vendor = join(here, 'vendor');
    if (!existsSync(vendor)) {
      const jb = findJb();
      if (!jb) throw new Error('jsonnetfile.json has dependencies but jb is not installed (fetch-tools.mjs)');
      const install = spawnSync(jb, ['install'], { cwd: here, encoding: 'utf8' });
      if (install.status !== 0) throw new Error(`jb install failed: ${install.stderr}`);
    }
    libraryPaths.push('-J', vendor);
  }
  const output = new Map();
  for (const file of sourceFiles()) {
    const result = spawnSync(path, [
      ...libraryPaths,
      '--ext-str', `sources=${sources.join(',')}`,
      '--ext-code', `includePlanned=${includePlanned}`,
      '--ext-str', `chartSet=${chartSet()}`,
      join(here, 'src', file),
    ], { encoding: 'utf8', maxBuffer: 64 * 1024 * 1024 });
    if (result.status !== 0) throw new Error(`jsonnet failed on ${file}:\n${result.stderr}`);
    const dashboard = JSON.parse(result.stdout);
    output.set(dashboard.uid, result.stdout);
  }
  return output;
}

const normalize = (text) => text.replace(/\r\n/g, '\n');

export function compare(built, directory) {
  const differences = [];
  for (const [uid, text] of built) {
    const file = join(directory, `${uid}.json`);
    if (!existsSync(file)) differences.push(`${uid}.json is missing`);
    else if (normalize(readFileSync(file, 'utf8')) !== normalize(text)) differences.push(`${uid}.json differs from a fresh build`);
  }
  if (existsSync(directory)) {
    for (const name of readdirSync(directory).filter((entry) => entry.endsWith('.json'))) {
      if (!built.has(name.slice(0, -'.json'.length))) differences.push(`${name} is not produced by any source (a retired dashboard must be deleted)`);
    }
  }
  return differences;
}

export function listSkipped({ sources = defaultSources(), includePlanned = false } = {}) {
  const inventory = loadInventory();
  const lines = [];
  for (const { spec } of loadAllSpecs(join(here, 'src'))) {
    const { generated, skipped } = expectedPanels(spec, { inventory, sources, includePlanned });
    lines.push(`${spec.uid}: ${generated.length} generated, ${skipped.length} skipped`);
    for (const item of skipped) lines.push(`  ${item.id} ${item.title}: ${item.blockers.join('; ')}`);
  }
  return lines;
}

function main() {
  const args = process.argv.slice(2);
  const option = (name) => (args.includes(name) ? args[args.indexOf(name) + 1] : undefined);
  const sources = option('--sources')?.split(',') ?? defaultSources();
  const includePlanned = args.includes('--include-planned');
  const directory = option('--out') ?? dashboardDirectory;
  if (args.includes('--list-skipped')) {
    console.log(listSkipped({ sources, includePlanned }).join('\n'));
    return;
  }
  if (!args.includes('--write') && !args.includes('--check')) {
    console.error('Use --write, --check or --list-skipped. See the header of build.mjs.');
    process.exit(2);
  }
  let built;
  try {
    built = buildAll({ sources, includePlanned });
  } catch (error) {
    console.error(error.message);
    process.exit(2);
  }
  if (args.includes('--check')) {
    const differences = compare(built, directory);
    for (const difference of differences) console.error(difference);
    console.log(`${built.size} dashboards, ${differences.length} differences.`);
    process.exit(differences.length > 0 ? 1 : 0);
  }
  mkdirSync(directory, { recursive: true });
  for (const name of readdirSync(directory).filter((entry) => entry.endsWith('.json'))) {
    if (!built.has(name.slice(0, -'.json'.length))) rmSync(join(directory, name));
  }
  for (const [uid, text] of built) writeFileSync(join(directory, `${uid}.json`), text);
  console.log(`${built.size} dashboards written to ${directory}.`);
}

if (process.argv[1] && fileURLToPath(import.meta.url) === process.argv[1]) main();
