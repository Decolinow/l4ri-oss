// Transient accounts of the harness scenarios (auth, chat). The API has no route that deletes a user, so these accounts have stable names
// (`lari-demo-tmp-<scenario>-...`, no timestamp) and are DEACTIVATED when the scenario ends (a deactivated account cannot sign in); the next
// run finds them and reuses them. Their password is derived from the harness password (never printed, never stored).
import { createHash } from 'node:crypto';
import { clip, redactor } from './util.mjs';

const messageOf = (response) => response.json?.message ?? response.json?.detail ?? response.text ?? '';
export const emailOf = (name) => `${name}@example.test`;

/** A password of the transient account: stable for one harness password, unknown to anyone else. */
export function passwordOf(ctx, name) {
  const password = `${createHash('sha256').update(`${ctx.client.password}|${name}`).digest('base64url').slice(0, 24)}-aA1!`;
  redactor.add(password);
  return password;
}

export const loginAs = (ctx, name, password = passwordOf(ctx, name)) => ctx.client.post('/api/auth/login', { tenantId: ctx.client.tenant, identifier: name, password }, { auth: false });
export const findUser = async (ctx, name) => ((await ctx.client.get('/api/admin/users', { expect: 200 })).json ?? []).find((user) => user.userName === name);

/** Deactivates the account again at the end of the scenario, or of the run with `scenario: false` (also with --keep: a deactivated account is the resting state). Register it BEFORE the cleanups that need the account: cleanups run in reverse. */
export function deactivateLater(ctx, name, { scenario = true } = {}) {
  ctx.defer(`deactivate the account ${name}`, async () => {
    const current = await findUser(ctx, name);
    if (current?.isActive) await ctx.client.put(`/api/admin/users/${current.userId}`, { isActive: false, profileIds: current.profileIds });
  }, { always: true, scenario });
}

/** Puts the account in the state the scenario needs: created when missing, active, with the given access profile ids (built-in ids such as `viewer`, or custom ids). Returns the profile. */
export async function ensureAccount(t, ctx, name, { profileIds = ['viewer'], scenario = true } = {}) {
  const { client } = ctx;
  let user = await findUser(ctx, name);
  if (!user) {
    const created = await client.post('/api/auth/profiles', { userName: name, email: emailOf(name), displayName: name, password: passwordOf(ctx, name), profileIds });
    t.must(`the transient account ${name} is created (HTTP 200)`, created.status === 200, `HTTP ${created.status} ${clip(messageOf(created), 200)}`);
    user = created.json;
  }
  deactivateLater(ctx, name, { scenario });
  if (!user.isActive || JSON.stringify(user.profileIds) !== JSON.stringify(profileIds)) {
    const updated = await client.put(`/api/admin/users/${user.userId}`, { isActive: true, profileIds });
    t.must(`the account ${name} is active with its profiles`, updated.status === 200, `HTTP ${updated.status} ${clip(messageOf(updated), 200)}`);
    user = updated.json;
  }
  return user;
}

