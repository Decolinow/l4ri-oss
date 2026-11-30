// Stage 7: custom access profiles (after seed1.mjs, the users exist). Idempotent: a profile that exists by name is kept.
// Creates custom profiles, a clone of the built-in Viewer, one unused profile (for the delete confirmation) and gives one profile to a user,
// so that the "Used by" panel and the delete guard have content. The agent that requires a profile is not seeded here (see the README).
import { api as rawApi } from './lib.mjs'; import { login } from './seed1.mjs';
const api = async (...a) => { try { return await rawApi(...a); } catch (e) { console.log('ERR', e.message.slice(0, 300)); return null; } };

export const PROFILES = [
  { name: 'Run auditor', description: 'Reads the run history and the audit trail of the whole tenant, changes nothing.', permissions: ['lari.audit.read', 'lari.runs.read_all'] },
  { name: 'Knowledge curator', description: 'Manages collections, memory policies and the graph.', permissions: ['lari.knowledge.manage'] },
  { name: 'Temporary profile', description: 'Not used by anyone: the delete confirmation scene removes it.', permissions: ['lari.usage.read'] },
];

export async function seedAccessProfiles() {
  const t = await login('ada.admin');
  const list = async () => (await api('GET', '/api/admin/access-profiles', t))?.items ?? [];
  let items = await list();
  for (const profile of PROFILES) if (!items.some((item) => item.name === profile.name)) await api('POST', '/api/admin/access-profiles', t, profile);
  if (!items.some((item) => item.name === 'Support viewer')) await api('POST', '/api/admin/access-profiles/viewer/clone', t, { name: 'Support viewer' });
  items = await list();
  const users = Object.fromEntries(((await api('GET', '/api/admin/users', t)) ?? []).map((u) => [u.userName, u]));
  const auditor = items.find((item) => item.name === 'Run auditor');
  const ben = users['ben.carter'];
  if (auditor && ben) await api('PUT', `/api/admin/users/${ben.userId}`, t, { isActive: ben.isActive, profileIds: Array.from(new Set([...(ben.profileIds ?? []), auditor.id])) });
  console.log('access profiles', (await list()).map((item) => `${item.name}(${item.userCount ?? 0})`).join(', '));
}
if (process.argv[1].endsWith('seed7.mjs')) await seedAccessProfiles();
