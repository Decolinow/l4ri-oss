// A clean, realistic usage history for the Analytics pictures on a live stack: node live-usage.mjs up | down | status
// The usage ledger of a stack that ran the real tests holds hundreds of test agents and users, and its rows cannot be deleted. So the pictures of the
// analytics screens are taken in a tenant of their own, "Northwind Outfitters" (id northwind-outfitters), that exists for nothing else: `up` creates it with
// a handful of fictional people (the people sign in with throwaway passwords that are generated here, kept in memory and never printed), four agents named
// like those of a real company (Support Assistant, Contracts Reviewer, Billing FAQ, Product Docs with a small knowledge collection) and then makes a short
// history of real chat and agent runs with inexpensive models, so every figure on the screen comes from a real model call.
// Prerequisite: the tenant needs its own provider keys (a key belongs to a tenant's module settings). Configure the Anthropic (and, for the Product Docs
// embeddings, the Google Gemini) module of the tenant in Administration > Modules after `up` created it (the first `up` stops with that message when a key is missing),
// or copy the stored module settings of another tenant of the same database. The scenes sign in to the tenant, which needs the multi-tenant mode: `up` switches the host
// to it while it works and puts the mode back at the end (the analytics scenes switch it for their own length); `down` only restores the mode again and, with `LARI_DROP_USAGE_TENANT=1`, deletes the tenant (the usage of a tenant is an append-only ledger and stays otherwise).
// Needs LARI_API, LARI_ADMIN_USER and LARI_ADMIN_PASSWORD (or LARI_TEST_USER and LARI_TEST_PASSWORD). Everything is invented; the e-mail addresses use example.test.
import crypto from 'node:crypto';
import { USAGE_TENANT, USAGE_PEOPLE, USAGE_AGENTS, USAGE_DOCS, USAGE_QUESTIONS } from './live-usage-data.mjs';
const API = process.env.LARI_API || 'http://localhost:8080';
const USER = process.env.LARI_ADMIN_USER || process.env.LARI_TEST_USER, PASSWORD = process.env.LARI_ADMIN_PASSWORD || process.env.LARI_TEST_PASSWORD;
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
async function call(method, url, token, body, form) {
  const res = await fetch(API + url, { method, headers: { ...(form ? {} : { 'content-type': 'application/json' }), ...(token ? { authorization: 'Bearer ' + token } : {}) }, body: form ?? (body === undefined ? undefined : JSON.stringify(body)) });
  const text = await res.text(); let json; try { json = JSON.parse(text); } catch { json = text; }
  return { status: res.status, ok: res.ok, json };
}
const must = (r, what) => { if (!r.ok) throw new Error(`${what} -> ${r.status} ${JSON.stringify(r.json).slice(0, 200)}`); return r.json; };
const login = async (tenantId, userName, password) => must(await call('POST', '/api/auth/login', null, { tenantId, userName, password }), `sign-in ${userName}@${tenantId}`).accessToken;

async function waitRun(token, runId) {
  for (let i = 0; i < 180; i++) {
    const ev = await call('GET', `/api/lari/runs/${runId}/events?afterSequence=0`, token);
    if (Array.isArray(ev.json) && ev.json.some((e) => ['RunCompleted', 'RunFailed', 'RunCancelled'].includes(e.type))) return ev.json.some((e) => e.type === 'RunCompleted');
    await sleep(1000);
  }
  return false;
}

export async function up() {
  if (!USER || !PASSWORD) throw new Error('Set LARI_ADMIN_USER and LARI_ADMIN_PASSWORD (see scripts/screenshots/README.md).');
  const root = await login('default', USER, PASSWORD);
  const before = must(await call('GET', '/api/admin/tenants', root), 'tenants');
  if (!(before.tenants ?? []).some((t) => t.id === USAGE_TENANT.id)) must(await call('POST', '/api/admin/tenants', root, { tenantId: USAGE_TENANT.id, displayName: USAGE_TENANT.name }), 'create tenant');
  if (before.tenantMode !== 'MultiTenant') must(await call('PUT', '/api/admin/tenants/mode', root, { tenantMode: 'MultiTenant' }), 'multi-tenant mode');
  const admin = await login(USAGE_TENANT.id, USER, PASSWORD);
  const modules = must(await call('GET', '/api/admin/modules', admin), 'modules');
  for (const name of ['anthropic', 'google-gemini', 'qdrant']) {
    const m = modules.find((x) => x.name === name);
    if ((m?.missingRequiredParameters ?? []).length > 0) throw new Error(`The module ${name} of the tenant ${USAGE_TENANT.id} needs its ${m.missingRequiredParameters.join(', ')}: configure it in Administration > Modules of that tenant (see the header of this file), then run up again.`);
    must(await call('PUT', `/api/admin/modules/${name}`, admin, { isEnabled: true }), `enable ${name}`);
  }
  const profiles = must(await call('GET', '/api/admin/access-profiles', admin), 'profiles').items;
  const people = [];
  const users = must(await call('GET', '/api/admin/users', admin), 'users');
  for (const person of USAGE_PEOPLE) {
    const password = crypto.randomBytes(18).toString('base64url') + 'aA1!';
    let user = users.find((u) => u.email === person.email || u.displayName === person.displayName);
    if (!user) {
      const created = must(await call('POST', '/api/auth/profiles', admin, { userName: person.userName, displayName: person.displayName, email: person.email, password, profileIds: [] }), `create ${person.userName}`);
      user = { userId: created.userId ?? created.id }; person.fresh = true;
    }
    must(await call('PUT', `/api/admin/users/${user.userId}`, admin, { isActive: true, profileIds: [profiles.find((p) => p.id === person.profile)?.id ?? person.profile] }), `profile ${person.userName}`);
    people.push({ ...person, password: person.fresh ? password : null });
  }
  // the knowledge collection of the Product Docs agent
  const collections = must(await call('GET', '/api/admin/rag/collections', admin), 'collections');
  let collection = collections.find((c) => c.name === USAGE_AGENTS.docs.collection);
  if (!collection) collection = must(await call('POST', '/api/admin/rag/collections', admin, { name: USAGE_AGENTS.docs.collection, description: 'Product guides, care instructions and the returns policy of Northwind Outfitters.', embeddingDimensions: 3072, isEnabled: true, embeddingModuleName: 'google-gemini', embeddingModel: null }), 'collection');
  const have = new Set(must(await call('GET', `/api/admin/rag/collections/${collection.id}/documents`, admin), 'documents').map((d) => d.title));
  for (const doc of USAGE_DOCS.filter((d) => !have.has(d.title))) {
    const form = new FormData(); form.append('File', new Blob([doc.content], { type: 'text/markdown' }), doc.file); form.append('Title', doc.title); form.append('Importance', '3');
    must(await call('POST', `/api/admin/rag/collections/${collection.id}/documents/upload`, admin, undefined, form), `upload ${doc.title}`);
  }
  for (let i = 0; i < 90; i++) { const docs = must(await call('GET', `/api/admin/rag/collections/${collection.id}/documents`, admin), 'documents'); if (docs.length >= USAGE_DOCS.length && !docs.some((d) => d.status === 'Processing')) break; await sleep(2000); }
  // the agents
  const agents = must(await call('GET', '/api/admin/agents', admin), 'agents');
  for (const a of Object.values(USAGE_AGENTS)) {
    if (agents.some((x) => x.name === a.name)) continue;
    const spec = { name: a.name, description: a.description, isEnabled: true, chatClientName: a.provider, modelId: a.model, systemPrompt: a.systemPrompt, tags: ['support'] };
    if (a.collection) spec.knowledgeBases = [collection.vectorStoreName];
    must(await call('POST', '/api/admin/agents', admin, spec), `agent ${a.name}`);
  }
  // the history: real runs, a few per person, spread over the agents
  const tokens = new Map([[USER, admin]]);
  for (const p of people) if (p.password) tokens.set(p.userName, await login(USAGE_TENANT.id, p.userName, p.password));
  if (tokens.size < 2) { console.log('the tenant already has its people (their throwaway passwords are gone): only the administrator runs now'); }
  const who = [...tokens.keys()];
  let done = 0, failed = 0;
  const queue = USAGE_QUESTIONS.map((q, i) => ({ ...q, who: who[(i * 7 + 3) % who.length] }));
  const worker = async () => {
    for (let item; (item = queue.shift());) {
      const started = await call('POST', '/api/lari/runs', tokens.get(item.who), { input: item.text, agentName: USAGE_AGENTS[item.agent].name });
      if (!started.ok) { failed++; console.log('run refused', started.status); continue; }
      (await waitRun(tokens.get(item.who), started.json.runId)) ? done++ : failed++;
    }
  };
  await Promise.all([worker(), worker(), worker()]);
  console.log(`usage history ready in ${USAGE_TENANT.id}: ${done} runs completed, ${failed} failed`);
  // the scenes switch the host to the multi-tenant mode for their length (lib.mjs inMultiTenant): the mode is put back here
  if (before.tenantMode !== 'MultiTenant') must(await call('PUT', '/api/admin/tenants/mode', root, { tenantMode: before.tenantMode }), 'tenant mode back');
}

export async function down() {
  const root = await login('default', USER, PASSWORD);
  const modeBefore = 'SingleTenant';
  if (process.env.LARI_DROP_USAGE_TENANT === '1') { const r = await call('DELETE', `/api/admin/tenants/${encodeURIComponent(USAGE_TENANT.id)}`, root); console.log('delete tenant', r.status); }
  must(await call('PUT', '/api/admin/tenants/mode', root, { tenantMode: modeBefore }), 'tenant mode back');
  console.log('tenant mode back to', modeBefore);
}

if (process.argv[1]?.endsWith('live-usage.mjs')) {
  const cmd = process.argv[2] || 'status';
  if (cmd === 'up') await up(); else if (cmd === 'down') await down();
  else { const root = await login('default', USER, PASSWORD); const t = must(await call('GET', '/api/admin/tenants', root), 'tenants'); console.log(t.tenantMode, (t.tenants ?? []).map((x) => x.id).join(', ')); }
}
