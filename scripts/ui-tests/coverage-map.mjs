#!/usr/bin/env node
// Prints the coverage map of the real UI validation: the screens of the web console (read from frontend/packages/web, see lib/routes.mjs)
// against the scenarios that declare them in `routes`. A screen is "rendered" when only the sweep scenarios (routes: ['*']) open it and
// "exercised" when a scenario names it, so a person's actions on it are asserted. Static analysis: no browser, no host.
//   node scripts/ui-tests/coverage-map.mjs            a table of the screens and the totals
//   node scripts/ui-tests/coverage-map.mjs --json     the whole map as JSON
//   node scripts/ui-tests/coverage-map.mjs --root <dir>   read another checkout
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { readdirSync } from 'node:fs';
import { parseArgs } from 'node:util';
import { listScreens } from './lib/routes.mjs';

const here = dirname(fileURLToPath(import.meta.url));

/** Loads the scenarios of every suite file: `{ id, routes, pending }`. */
export async function loadScenarios(root) {
  const directory = join(root, 'scripts', 'ui-tests', 'scenarios');
  const found = [];
  for (const file of readdirSync(directory).filter((name) => name.endsWith('.mjs')).sort()) {
    const module = await import(pathToFileURL(join(directory, file)).href);
    for (const scenario of module.scenarios ?? []) found.push({ id: scenario.id, routes: scenario.routes ?? [], pending: Boolean(scenario.pending) });
  }
  return found;
}

/** Maps every screen to the scenarios that render it (the sweeps) and the ones that exercise it (name the route). Pure. */
export function mapScreens(screens, scenarios) {
  return screens.map((screen) => {
    const exercised = scenarios.filter((scenario) => !scenario.pending && scenario.routes.includes(screen.path)).map((scenario) => scenario.id);
    const rendered = scenarios.filter((scenario) => !scenario.pending && scenario.routes.includes('*')).map((scenario) => scenario.id);
    const pending = scenarios.filter((scenario) => scenario.pending && scenario.routes.includes(screen.path)).map((scenario) => scenario.id);
    return { path: screen.path, kind: screen.kind, status: exercised.length ? 'exercised' : pending.length ? 'pending' : rendered.length ? 'rendered' : 'not covered', exercised, pending, rendered };
  });
}

export const totals = (mapped) => ({ total: mapped.length, exercised: mapped.filter((entry) => entry.status === 'exercised').length, pending: mapped.filter((entry) => entry.status === 'pending').length, rendered: mapped.filter((entry) => entry.status === 'rendered').length, 'not covered': mapped.filter((entry) => entry.status === 'not covered').length });

export async function buildMap(root) {
  return mapScreens(listScreens(root), await loadScenarios(root));
}

async function main() {
  const { values } = parseArgs({ options: { root: { type: 'string' }, json: { type: 'boolean', default: false } } });
  const root = values.root ? resolve(values.root) : resolve(here, '..', '..');
  const mapped = await buildMap(root);
  if (values.json) { console.log(JSON.stringify({ totals: totals(mapped), screens: mapped }, null, 2)); return; }
  console.log('| Screen | Status | Exercised by |');
  console.log('| --- | --- | --- |');
  for (const entry of mapped) console.log(`| \`${entry.path}\` | ${entry.status} | ${[...entry.exercised, ...entry.pending.map((id) => `${id} (pending)`)].join(', ')} |`);
  const sum = totals(mapped);
  console.log(`\nTotal: ${sum.total} screens; ${sum.exercised} exercised, ${sum.pending} pending, ${sum.rendered} only rendered by the sweeps, ${sum['not covered']} not covered.`);
}

if (process.argv[1] && resolve(process.argv[1]) === fileURLToPath(import.meta.url)) await main();
