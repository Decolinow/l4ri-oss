#!/usr/bin/env node
// Removes what real-test runs left behind (a run that was stopped, or one made with --keep): the transient objects of the scenarios
// (names that start with `lari-demo-tmp-` / `lari_demo_tmp_`) and the objects of older runs (`rt-`): agents, RAG collections, API
// tools, MCP servers, skills, prompts and memory policies, and the budgets of the agents it deletes. Dry run by default.
// The BASE DATA of the "Lari Docs Support Desk" (`lari-demo-...`, `lari_demo_...`) is not touched unless --fixtures is given: it is
// meant to stay on the host. (`run.mjs --reset-fixtures` deletes it and registers it again.)
//   node scripts/real-tests/cleanup.mjs --url http://localhost:8080                       (lists what it would delete)
//   node scripts/real-tests/cleanup.mjs --url http://localhost:8080 --delete              (deletes it)
//   node scripts/real-tests/cleanup.mjs --url http://localhost:8080 --delete --fixtures   (also the base data)
// Credentials only through LARI_TEST_USER and LARI_TEST_PASSWORD (tenant LARI_TENANT, default "default"). Node 22 or later, built-ins only.
import { parseArgs } from 'node:util';
import { ApiClient } from './lib/client.mjs';
import { deleteDemoObjects } from './lib/fixtures.mjs';
import { PERSIST_PREFIX } from './lib/fixture-core.mjs';

const { values: args } = parseArgs({
  options: {
    url: { type: 'string' },
    delete: { type: 'boolean', default: false },
    fixtures: { type: 'boolean', default: false },
    prefix: { type: 'string', default: 'rt-' }
  }
});
const url = args.url ?? process.env.LARI_URL;
if (!url) throw new Error('Pass --url or set LARI_URL.');
const client = new ApiClient({ url, tenant: process.env.LARI_TENANT ?? 'default', user: process.env.LARI_TEST_USER, password: process.env.LARI_TEST_PASSWORD });

const prefixes = [args.prefix, 'lari-demo-tmp-', 'lari_demo_tmp_', PERSIST_PREFIX];
if (args.fixtures) prefixes.push('lari-demo-', 'lari_demo_');
const removed = await deleteDemoObjects(client, { filter: (name) => prefixes.some((prefix) => String(name ?? '').startsWith(prefix)), dryRun: !args.delete });
for (const item of removed) console.log(item.dryRun ? `would delete ${item.kind}: ${item.name}` : `${item.ok ? 'deleted' : `FAILED (HTTP ${item.status})`} ${item.kind}: ${item.name}`);
console.log(removed.length === 0 ? 'Nothing to clean.' : args.delete ? `Processed ${removed.length} objects.` : `${removed.length} objects found; run again with --delete to remove them.${args.fixtures ? '' : ' (The base data lari-demo-* stays unless --fixtures is given.)'}`);
