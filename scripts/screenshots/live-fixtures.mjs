// Realistic gallery data for a LIVE stack (the synthetic stack gets its data from seed7.mjs). The pictures must look like an installation of a real company, so
// the data they show is a small fictional set of Northwind Outfitters (people, access profiles, conversations, budgets), not the transient objects of the real tests:
//   node live-fixtures.mjs up      removes the leftovers of the real tests that the screens would show, then creates the gallery data
//   node live-fixtures.mjs down    removes what it can of exactly this data again (never anything else)
//   node live-fixtures.mjs clean   only the leftover removal (access profiles and conversations of earlier test rounds, the profiles of the deactivated test accounts)
// Everything is found by its exact name from the lists below, never by a prefix, so the cleanup cannot touch other data. The people get random passwords that are never
// printed or kept (nobody signs in as them); the host has no route to delete a user, so `down` deactivates them and takes their profiles away, and `up` reactivates them.
// The empty second tenant of the access profile "empty state" scene stays (a deleted tenant keeps its id reserved); set LARI_EMPTY_TENANT for another id.
import crypto from 'node:crypto'; import fs from 'node:fs'; import os from 'node:os'; import path from 'node:path';
import { api, tokenFor, DEMO } from './lib.mjs';

/** The access profiles of the gallery (the scenes edit, review, delete-guard and delete-confirm these). */
export const PROFILE = { auditor: 'Run auditor', curator: 'Knowledge curator', temporary: 'Seasonal reviewer', integrations: 'Integration owner', costs: 'Cost controller' };
export const PROFILE_DEFS = [
  { name: PROFILE.auditor, description: 'Reads the run history and the audit trail of the whole tenant, changes nothing.', permissions: ['lari.audit.read', 'lari.runs.read_all'] },
  { name: PROFILE.curator, description: 'Manages collections, memory policies and the graph.', permissions: ['lari.knowledge.manage'] },
  { name: PROFILE.integrations, description: 'Registers the API tools and MCP servers that agents may call.', permissions: ['lari.integrations.manage', 'lari.runs.execute'] },
  { name: PROFILE.costs, description: 'Sets budgets and reads the usage and cost reports.', permissions: ['lari.billing.manage', 'lari.usage.read'] },
  { name: PROFILE.temporary, description: 'For the holiday reviewers; not used by anyone at the moment.', permissions: ['lari.usage.read'] },
];
const MAIL = 'northwind.example.test';
/** The people: login, name, e-mail and the profile they hold (a built-in profile is named by its id). */
export const PEOPLE = [
  { userName: 'owen.hartley', displayName: 'Owen Hartley', profile: PROFILE.auditor },
  { userName: 'priya.nair', displayName: 'Priya Nair', profile: 'developer' },
  { userName: 'marcus.webb', displayName: 'Marcus Webb', profile: 'operator' },
  { userName: 'elena.rossi', displayName: 'Elena Rossi', profile: PROFILE.curator },
  { userName: 'dev.patel', displayName: 'Dev Patel', profile: PROFILE.integrations },
  { userName: 'sofia.lindgren', displayName: 'Sofia Lindgren', profile: PROFILE.costs },
  { userName: 'hana.kobayashi', displayName: 'Hana Kobayashi', profile: 'viewer' },
].map((p) => ({ ...p, email: `${p.userName}@${MAIL}` }));
/** The person that the "Used by" and "Users" scenes talk about. */
export const USER = PEOPLE[0];
export const EMPTY_TENANT = process.env.LARI_EMPTY_TENANT || 'northwind-eu';
/** Earlier conversations of the administrator (created empty, with a title: no model call, no cost). */
export const CHATS = [
  'Draft a reply to a customer asking about returning worn boots',
  'Compare the waterproof jackets in the autumn catalogue',
  'Summarise last week\'s shipping delays by carrier',
  'How do I add a price override for a new model?',
  'Explain the difference between full-text and vector memory',
  'Plan the spring catalogue refresh',
];
/** Non-blocking budgets, so that the Budgets screen shows live figures (found by their definition; only those that this tool created are removed again). */
export const BUDGETS = [
  { scope: 'tenant', limitType: 'Tokens', limit: 50_000_000, period: 'Monthly', alertThreshold: 0.8 },
  { scope: 'agent', agent: 'lari-demo-docs-assistant', limitType: 'Tokens', limit: 5_000_000, period: 'Monthly', alertThreshold: 0.8 },
  { scope: 'agent', agent: 'lari-demo-ops-assistant', limitType: 'Currency', limit: 20, period: 'Monthly', alertThreshold: 0.7 },
];
const STATE = path.join(os.tmpdir(), 'lari-gallery-fixtures-state.json');
const readState = () => { try { return JSON.parse(fs.readFileSync(STATE, 'utf8')); } catch { return {}; } };
const token = () => tokenFor(DEMO.login);
const tolerant = async (...a) => { try { return await api(...a); } catch (e) { console.log('note:', String(e.message).slice(0, 160)); return null; } };

/** Test accounts of the real tests are deactivated and cannot be deleted; their access profiles would still be counted and listed, so they are taken away. */
async function clean(t) {
  const users = await api('GET', '/api/admin/users', t);
  for (const u of users.filter((x) => x.userName.startsWith('lari-demo-tmp-') && !x.isActive && (x.profileIds?.length ?? 0) > 0)) await tolerant('PUT', `/api/admin/users/${u.userId}`, t, { isActive: false, profileIds: [] });
  for (const p of (await api('GET', '/api/admin/access-profiles', t)).items) if (!p.builtIn && p.name.startsWith('lari-demo-tmp-')) await tolerant('DELETE', `/api/admin/access-profiles/${p.id}`, t);
  for (const s of await api('GET', '/api/lari/sessions', t)) await tolerant('DELETE', `/api/lari/sessions/${s.id}`, t);
  console.log('leftovers of the test rounds removed');
}

export async function up() {
  const t = await token();
  await clean(t);
  const profiles = async () => (await api('GET', '/api/admin/access-profiles', t)).items;
  for (const def of PROFILE_DEFS) if (!(await profiles()).some((p) => p.name === def.name)) await api('POST', '/api/admin/access-profiles', t, def);
  const list = await profiles(); const idOf = (name) => (list.find((p) => p.id === name || p.name === name))?.id;
  const users = await api('GET', '/api/admin/users', t);
  for (const person of PEOPLE) {
    let user = users.find((u) => u.userName === person.userName);
    if (!user) {
      const created = await api('POST', '/api/auth/profiles', t, { userName: person.userName, displayName: person.displayName, email: person.email, password: crypto.randomBytes(18).toString('base64url') + 'aA1!', profileIds: [] });
      user = { userId: created.userId ?? created.id };
    }
    await api('PUT', `/api/admin/users/${user.userId}`, t, { isActive: true, profileIds: [idOf(person.profile)] });
  }
  const tenants = (await api('GET', '/api/admin/tenants', t)).tenants ?? [];
  if (!tenants.some((x) => x.id === EMPTY_TENANT)) await api('POST', '/api/admin/tenants', t, { tenantId: EMPTY_TENANT, displayName: 'Northwind Europe' });
  for (const title of CHATS) await api('POST', '/api/lari/sessions', t, { title });
  const agents = await api('GET', '/api/lari/agents', t); const made = [];
  const existing = (await api('GET', '/api/admin/budgets', t)) ?? [];
  for (const b of BUDGETS) {
    const agentId = b.agent ? agents.find((a) => a.name === b.agent)?.id ?? null : null;
    if (b.agent && !agentId) { console.log('note: agent', b.agent, 'missing, budget skipped'); continue; }
    if (existing.some((x) => (x.agentId ?? null) === agentId && !x.userId && x.limitType === b.limitType && x.period === b.period && Number(x.limit) === b.limit)) continue;
    const body = { userId: null, agentId, limitType: b.limitType, limit: b.limit, period: b.period, alertThreshold: b.alertThreshold, isActive: true, currency: 'USD' };
    if (b.limitType === 'Tokens') body.maxTokensTotal = b.limit;
    made.push((await api('POST', '/api/admin/budgets', t, body)).id);
  }
  fs.writeFileSync(STATE, JSON.stringify({ budgets: [...(readState().budgets ?? []), ...made] }));
  console.log('gallery data ready; empty tenant:', EMPTY_TENANT);
}

export async function down() {
  const t = await token();
  const users = await api('GET', '/api/admin/users', t);
  for (const person of PEOPLE) { const u = users.find((x) => x.userName === person.userName); if (u) await tolerant('PUT', `/api/admin/users/${u.userId}`, t, { isActive: false, profileIds: [] }); }
  const names = new Set(PROFILE_DEFS.map((d) => d.name));
  for (const p of (await api('GET', '/api/admin/access-profiles', t)).items) if (!p.builtIn && names.has(p.name)) await tolerant('DELETE', `/api/admin/access-profiles/${p.id}`, t);
  for (const s of await api('GET', '/api/lari/sessions', t)) if (CHATS.includes(s.title)) await tolerant('DELETE', `/api/lari/sessions/${s.id}`, t);
  for (const id of readState().budgets ?? []) await tolerant('DELETE', `/api/admin/budgets/${id}`, t);
  fs.rmSync(STATE, { force: true });
  if (process.env.LARI_DROP_TENANT && ((await api('GET', '/api/admin/tenants', t)).tenants ?? []).some((x) => x.id === EMPTY_TENANT)) await tolerant('DELETE', `/api/admin/tenants/${encodeURIComponent(EMPTY_TENANT)}`, t);
  console.log('gallery data removed (the people stay, deactivated)');
}

if (process.argv[1].endsWith('live-fixtures.mjs')) {
  const cmd = process.argv[2];
  if (cmd === 'up') await up(); else if (cmd === 'down') await down(); else if (cmd === 'clean') await clean(await token()); else console.log('usage: node live-fixtures.mjs up|down|clean');
}
