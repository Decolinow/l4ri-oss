#!/usr/bin/env node
// Prepares a clean host for the real-world validation: creates the first administrator when the host asks for it and, when
// asked, a second plain user through the normal sign-up of the tenant (the per-user budget, price-permission and memory
// isolation scenarios need one). Idempotent: an existing administrator or user is left as it is. It never touches provider
// keys: those are entered in the admin console by the person who owns them (Administration, Platform setup, System, Status).
//   node scripts/real-tests/bootstrap.mjs --url http://localhost:8080
// Credentials only through the environment:
//   LARI_BOOTSTRAP_USER, LARI_BOOTSTRAP_PASSWORD, LARI_BOOTSTRAP_EMAIL, LARI_BOOTSTRAP_NAME   the administrator
//   LARI_TEST_USER2, LARI_TEST_PASSWORD2 (and optionally LARI_TEST_EMAIL2, LARI_TEST_NAME2)   the second user (optional)
//   LARI_TENANT (default "default")
// Node 22 or later, built-ins only.
import { parseArgs } from 'node:util';

const { values: args } = parseArgs({ options: { url: { type: 'string' } } });
const url = (args.url ?? process.env.LARI_URL ?? '').replace(/\/+$/, '');
if (!url) throw new Error('Pass --url or set LARI_URL.');
const tenantId = process.env.LARI_TENANT ?? 'default';
const need = (name) => {
  const value = process.env[name];
  if (!value) throw new Error(`Set ${name}.`);
  return value;
};

async function call(method, path, body, token) {
  const response = await fetch(url + path, {
    method,
    headers: { 'content-type': 'application/json', accept: 'application/json', ...(token ? { authorization: `Bearer ${token}` } : {}) },
    body: body === undefined ? undefined : JSON.stringify(body)
  });
  const text = await response.text();
  let json = null;
  try { json = JSON.parse(text); } catch { /* not JSON */ }
  return { status: response.status, json, text };
}

const status = (await call('GET', '/api/auth/status')).json;
if (!status) throw new Error(`The host at ${url} did not answer /api/auth/status.`);
console.log(`Host ${url}: requiresBootstrap=${status.requiresBootstrap}, tenantMode=${status.tenantMode}`);

const adminUser = need('LARI_BOOTSTRAP_USER');
const adminPassword = need('LARI_BOOTSTRAP_PASSWORD');
if (status.requiresBootstrap) {
  const created = await call('POST', '/api/auth/bootstrap', {
    tenantId,
    userName: adminUser,
    email: process.env.LARI_BOOTSTRAP_EMAIL ?? `${adminUser}@example.test`,
    displayName: process.env.LARI_BOOTSTRAP_NAME ?? adminUser,
    password: adminPassword
  });
  if (created.status !== 200 && created.status !== 201) throw new Error(`Creating the administrator answered HTTP ${created.status}: ${created.text.slice(0, 200)}`);
  console.log(`Created the administrator '${adminUser}' in tenant '${tenantId}'.`);
} else {
  console.log('The administrator already exists; nothing to create.');
}

const login = await call('POST', '/api/auth/login', { tenantId, identifier: adminUser, password: adminPassword });
if (login.status !== 200) throw new Error(`The administrator could not sign in (HTTP ${login.status}); check LARI_BOOTSTRAP_USER and LARI_BOOTSTRAP_PASSWORD.`);
console.log('The administrator can sign in.');

const second = process.env.LARI_TEST_USER2;
if (second) {
  const password = need('LARI_TEST_PASSWORD2');
  const existing = await call('POST', '/api/auth/login', { tenantId, identifier: second, password });
  if (existing.status === 200) {
    console.log(`The second user '${second}' already exists.`);
  } else {
    const registered = await call('POST', '/api/auth/register', {
      tenantId,
      userName: second,
      email: process.env.LARI_TEST_EMAIL2 ?? `${second}@example.test`,
      displayName: process.env.LARI_TEST_NAME2 ?? second,
      password
    });
    if (registered.status !== 200 && registered.status !== 201) throw new Error(`Registering '${second}' answered HTTP ${registered.status}: ${registered.text.slice(0, 200)} (self-registration may be off: Administration, Platform setup, System, Settings).`);
    console.log(`Registered the second user '${second}' (role Viewer, may run agents).`);
  }
}

console.log('\nNext: sign in to the admin console and enter the provider keys (Administration, Platform setup, System, Status: anthropic, google-gemini, openrouter), then run scripts/real-tests/run.mjs.');
