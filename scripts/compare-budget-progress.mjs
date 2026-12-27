#!/usr/bin/env node
// Compares what each replica says about every budget: wouldBlockNextCall and estimatedNextCallTokens of /api/admin/budgets/progress.
// Port-forward one port to each API pod and pass them all; save the values before a restart and compare after it.
//
//   LARI_TEST_USER=... LARI_TEST_PASSWORD=... node scripts/compare-budget-progress.mjs --url http://localhost:8081 --url http://localhost:8082 --save before.json
//   ... restart ...   node scripts/compare-budget-progress.mjs --url http://localhost:8081 --url http://localhost:8082 --compare before.json
//
// Exit code: 0 every replica agrees (and matches the saved file), 1 they differ, 2 bad arguments.
import { readFileSync, writeFileSync } from 'node:fs';
import { pathToFileURL } from 'node:url';
import { ApiClient } from './real-tests/lib/client.mjs';

const FIELDS = ['wouldBlockNextCall', 'estimatedNextCallTokens'];

/** The compared fields of a progress report, by budget id. */
export function pick(report) {
  return Object.fromEntries((report.budgets ?? [])
    .map((budget) => [budget.budgetId, Object.fromEntries(FIELDS.map((field) => [field, budget[field] ?? null]))])
    .sort(([a], [b]) => a.localeCompare(b)));
}

/** One line per value of `actual` that differs from `expected` (a budget missing on either side counts). */
export function differences(expected, actual, label) {
  const lines = [];
  for (const id of [...new Set([...Object.keys(expected), ...Object.keys(actual)])].sort()) {
    if (!expected[id] || !actual[id]) { lines.push(`${label}: budget ${id} is ${expected[id] ? 'missing' : 'new'}`); continue; }
    for (const field of FIELDS) {
      if (expected[id][field] !== actual[id][field]) lines.push(`${label}: budget ${id} ${field} ${actual[id][field]}, expected ${expected[id][field]}`);
    }
  }
  return lines;
}

async function main(argv) {
  const urls = [];
  let save = null;
  let compare = null;
  for (let i = 0; i < argv.length; i++) {
    const value = argv[i + 1];
    if (argv[i] === '--url' && value) urls.push(value);
    else if (argv[i] === '--save' && value) save = value;
    else if (argv[i] === '--compare' && value) compare = value;
    else { console.error(`Error: unknown or incomplete argument '${argv[i]}'.`); return 2; }
    i++;
  }
  const user = process.env.LARI_TEST_USER;
  const password = process.env.LARI_TEST_PASSWORD;
  if (urls.length === 0 || !user || !password) { console.error('Error: pass --url once per replica and set LARI_TEST_USER and LARI_TEST_PASSWORD.'); return 2; }
  const seen = [];
  for (const url of urls) {
    const client = new ApiClient({ url, tenant: process.env.LARI_TENANT || 'default', user, password });
    seen.push(pick((await client.request('GET', '/api/admin/budgets/progress', { expect: 200 })).json));
  }
  console.log(JSON.stringify(seen[0], null, 2));
  if (Object.keys(seen[0]).length === 0) { console.error('No budget to compare: create one near its limit first.'); return 1; }
  const lines = seen.slice(1).flatMap((values, index) => differences(seen[0], values, urls[index + 1]));
  if (compare) lines.push(...differences(JSON.parse(readFileSync(compare, 'utf8')), seen[0], `${urls[0]} against ${compare}`));
  if (save) writeFileSync(save, JSON.stringify(seen[0], null, 2));
  for (const line of lines) console.log(line);
  console.log(lines.length === 0 ? `The ${urls.length} replica(s) agree.` : `${lines.length} difference(s).`);
  return lines.length === 0 ? 0 : 1;
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  main(process.argv.slice(2)).then((code) => { process.exitCode = code; }, (error) => { console.error(`Error: ${error.message}`); process.exitCode = 1; });
}
