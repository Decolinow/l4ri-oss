// Sweeps the objects of earlier UI runs (names with the prefix `lari-ui-tmp-` / `lari_ui_tmp_`) so they never accumulate: the kinds the
// API harness knows (agents with their budgets, collections, tools, skills, prompts, policies, placeholders) through its own engine, plus the
// ones only the UI tests create (secrets, price overrides, chat sessions, access profiles, user accounts, tenants). Dry run when `dryRun` is set.
import { deleteDemoObjects } from '../../real-tests/lib/fixtures.mjs';
import { UI_TMP_PREFIX, isUiTmpName } from './names.mjs';

const rows = (response) => (Array.isArray(response.json) ? response.json : response.json?.items ?? []);

export async function sweepUiObjects(client, { dryRun = false } = {}) {
  const done = await deleteDemoObjects(client, { filter: isUiTmpName, dryRun });
  const record = (kind, name, ok, status = 0) => done.push({ kind, name, ok, status, ...(dryRun ? { dryRun: true } : {}) });

  const secrets = await client.get('/api/admin/secrets');
  if (secrets.ok) {
    for (const key of rows(secrets).filter((entry) => isUiTmpName(typeof entry === 'string' ? entry : entry.key))) {
      const name = typeof key === 'string' ? key : key.key;
      if (dryRun) record('secret', name, true);
      else { const removed = await client.del(`/api/admin/secrets/${encodeURIComponent(name)}`); record('secret', name, removed.ok || removed.status === 404, removed.status); }
    }
  }

  const overrides = await client.get('/api/admin/pricing/overrides');
  if (overrides.ok) {
    for (const item of rows(overrides).filter((entry) => isUiTmpName(entry.note) || isUiTmpName(entry.model))) {
      if (dryRun) record('price override', `${item.provider}/${item.model}`, true);
      else { const removed = await client.del(`/api/admin/pricing/overrides/${item.id}`); record('price override', `${item.provider}/${item.model}`, removed.ok || removed.status === 404, removed.status); }
    }
  }

  const sessions = await client.get('/api/lari/sessions');
  if (sessions.ok) {
    for (const item of rows(sessions).filter((entry) => isUiTmpName(entry.title))) {
      if (dryRun) record('chat session', item.title, true);
      else { const removed = await client.del(`/api/lari/sessions/${item.id}`); record('chat session', item.title, removed.ok || removed.status === 404, removed.status); }
    }
  }

  const memories = await client.get('/api/lari/memories');
  if (memories.ok) {
    for (const item of rows(memories).filter((entry) => String(entry.excerpt ?? '').includes(UI_TMP_PREFIX))) {
      if (dryRun) record('memory', item.id, true);
      else { const removed = await client.del(`/api/lari/memories/${item.id}`); record('memory', item.id, removed.ok || removed.status === 404, removed.status); }
    }
  }

  // Custom access profiles: a profile that a user (or an agent) still holds cannot be deleted, so the holders lose it first (a user left with
  // no profile gets the viewer one back, the resting state of the transient accounts), then the profile goes.
  const profiles = await client.get('/api/admin/access-profiles');
  if (profiles.ok) {
    const mine = rows(profiles).filter((entry) => !entry.builtIn && isUiTmpName(entry.name));
    const ids = new Set(mine.map((entry) => entry.id));
    if (mine.length > 0) {
      const holders = await client.get('/api/admin/users');
      for (const user of rows(holders).filter((entry) => (entry.profileIds ?? []).some((id) => ids.has(id)))) {
        const kept = user.profileIds.filter((id) => !ids.has(id));
        if (dryRun) record('user (drop profile)', user.userName, true);
        else { const updated = await client.put(`/api/admin/users/${user.userId}`, { isActive: user.isActive, profileIds: kept.length > 0 ? kept : ['viewer'] }); record('user (drop profile)', user.userName, updated.ok, updated.status); }
      }
      for (const profile of mine) {
        if (dryRun) record('access profile', profile.name, true);
        else { const removed = await client.del(`/api/admin/access-profiles/${encodeURIComponent(profile.id)}`); record('access profile', profile.name, removed.ok || removed.status === 404, removed.status); }
      }
    }
  }

  // The API has no route that deletes a user: the stable accounts are deactivated (their resting state), as the API harness does.
  const users = await client.get('/api/admin/users');
  if (users.ok) {
    for (const user of rows(users).filter((entry) => isUiTmpName(entry.userName) && entry.isActive)) {
      if (dryRun) record('user (deactivate)', user.userName, true);
      else { const updated = await client.put(`/api/admin/users/${user.userId}`, { isActive: false, profileIds: user.profileIds }); record('user (deactivate)', user.userName, updated.ok, updated.status); }
    }
  }

  const tenants = await client.get('/api/admin/tenants');
  if (tenants.ok) {
    for (const tenant of (tenants.json?.tenants ?? []).filter((entry) => isUiTmpName(entry.id) && entry.status !== 'Deleted')) {
      if (dryRun) record('tenant', tenant.id, true);
      else { const removed = await client.del(`/api/admin/tenants/${encodeURIComponent(tenant.id)}`); record('tenant', tenant.id, removed.ok || removed.status === 404, removed.status); }
    }
  }
  return done;
}
