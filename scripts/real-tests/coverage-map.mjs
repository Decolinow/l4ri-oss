#!/usr/bin/env node
// Prints the coverage map of the real-world validation: the routes of docs/api/index.md against the calls of the harness scenarios.
// Static analysis of the sources (no host, no network, node built-ins only). See lib/coverage.mjs for what "called" and "mentioned" mean.
//   node scripts/real-tests/coverage-map.mjs                  a table per area, then the totals
//   node scripts/real-tests/coverage-map.mjs --routes         also every route with its status and the scenario files that call it
//   node scripts/real-tests/coverage-map.mjs --scenarios-dir <dir> --api-doc <file.md>   add another repository's scenarios and route tables
//   node scripts/real-tests/coverage-map.mjs --json           the whole map as JSON
//   node scripts/real-tests/coverage-map.mjs --root <dir>     read scripts/real-tests and docs/api from another checkout (for example `git archive develop` output)
import { readFileSync, readdirSync } from 'node:fs';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { parseArgs } from 'node:util';
import { areaOf, countStatuses, mapCoverage, parseDocumentedRoutes } from './lib/coverage.mjs';

const here = dirname(fileURLToPath(import.meta.url));

/** The harness sources whose calls count: the scenarios and the libraries they use, as [{ name, source }]. Names are the file names. */
export function harnessFiles(root, scenarioDirs = []) {
  const files = [];
  for (const directory of scenarioDirs) {
    for (const name of readdirSync(directory).filter((entry) => entry.endsWith('.mjs') && !entry.endsWith('.test.mjs')).sort()) files.push({ name: name.replace(/\.mjs$/, ''), source: readFileSync(join(directory, name), 'utf8') });
  }
  for (const folder of ['scenarios', 'lib']) {
    const directory = join(root, 'scripts', 'real-tests', folder);
    for (const name of readdirSync(directory).filter((entry) => entry.endsWith('.mjs')).sort()) files.push({ name: folder === 'lib' ? `lib/${name}` : name.replace(/\.mjs$/, ''), source: readFileSync(join(directory, name), 'utf8') });
  }
  return files;
}

/** `scenarioDirs` and `apiDocs` add the scenarios and the documented routes of another repository (OC-1). */
export function buildMap(root, { scenarioDirs = [], apiDocs = [] } = {}) {
  const documents = [join(root, 'docs', 'api', 'index.md'), ...apiDocs];
  const routes = [...new Map(documents.flatMap((file) => parseDocumentedRoutes(readFileSync(file, 'utf8'))).map((route) => [route.key, route])).values()];
  return mapCoverage(routes, harnessFiles(root, scenarioDirs));
}

/** Routes grouped by area with their counts. */
export function byArea(mapped) {
  const areas = new Map();
  for (const route of mapped) {
    const area = areaOf(route.path);
    if (!areas.has(area)) areas.set(area, []);
    areas.get(area).push(route);
  }
  return [...areas.entries()].map(([area, routes]) => ({ area, routes, counts: countStatuses(routes), files: [...new Set(routes.flatMap((route) => route.called))].sort() })).sort((a, b) => a.area.localeCompare(b.area));
}

function main() {
  const { values } = parseArgs({ options: { root: { type: 'string' }, json: { type: 'boolean', default: false }, routes: { type: 'boolean', default: false }, 'scenarios-dir': { type: 'string', multiple: true }, 'api-doc': { type: 'string', multiple: true } } });
  const root = values.root ? resolve(values.root) : resolve(here, '..', '..');
  const mapped = buildMap(root, { scenarioDirs: values['scenarios-dir'], apiDocs: values['api-doc'] });
  if (values.json) {
    console.log(JSON.stringify({ totals: countStatuses(mapped), routes: mapped.map(({ key, heading, status, called, mentioned }) => ({ route: key, heading, status, called, mentioned })) }, null, 2));
    return;
  }
  console.log('| Area | Routes | Called | Mentioned | Not covered | Called by |');
  console.log('| --- | ---: | ---: | ---: | ---: | --- |');
  for (const { area, counts, files } of byArea(mapped)) console.log(`| \`${area}\` | ${counts.total} | ${counts.called} | ${counts.mentioned} | ${counts['not covered']} | ${files.join(', ')} |`);
  const totals = countStatuses(mapped);
  console.log(`\nTotal: ${totals.total} documented routes; ${totals.called} called, ${totals.mentioned} only mentioned, ${totals['not covered']} not covered.`);
  if (values.routes) for (const route of mapped) console.log(`${route.status.padEnd(12)} ${route.key.padEnd(70)} ${[...route.called, ...route.mentioned.map((name) => `(${name})`)].join(', ')}`);
}

if (process.argv[1] && resolve(process.argv[1]) === fileURLToPath(import.meta.url)) main();
