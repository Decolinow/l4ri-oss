// Stage 1: identity, tenants, modules.
 import { api, DEMO } from './lib.mjs';
export const USERS = [
  ['ben.carter', 'Ben Carter', 'ben.carter@example.com'],
  ['chloe.diaz', 'Chloe Diaz', 'chloe.diaz@example.com'],
  ['dev.patel', 'Dev Patel', 'dev.patel@example.com'],
  ['elena.rossi', 'Elena Rossi', 'elena.rossi@example.com'],
];
export const USER_PASSWORD = process.env.LARI_STAFF_PASSWORD;
export async function login(userName, tenantId = 'default', password = userName === DEMO.login ? process.env.LARI_ADMIN_PASSWORD : USER_PASSWORD) {
  const r = await api('POST', '/api/auth/login', null, { tenantId, userName, password });
  return r.accessToken;
}
export async function seedIdentity() {
  const t = await login(DEMO.login);
  await api('PUT', '/api/admin/tenants/default', t, { displayName: 'Northwind Outfitters' });
  await api('PUT', '/api/admin/tenants/mode', t, { tenantMode: 'MultiTenant' });
  const users = {};
  for (const [userName, displayName, email] of USERS) {
    const p = await api('POST', '/api/auth/profiles', t, { userName, email, displayName, password: USER_PASSWORD, profileIds: ['developer'] });
    users[userName] = p.userId ?? p.id;
  }
  const tenants = [['northwind-eu', 'Northwind Europe'], ['northwind-outlet', 'Northwind Outlet'], ['fabrikam-training', 'Fabrikam Training']];
  for (const [id, displayName] of tenants) await api('POST', '/api/admin/tenants', t, { tenantId: id, displayName });
  const all = await api('GET', '/api/admin/users', t);
  const byName = Object.fromEntries(all.map(u => [u.userName, u.userId]));
  const grant = async (tenant, names, perms = ['lari.runs.execute']) => { for (const n of names) await api('PUT', `/api/admin/tenants/${tenant}/access/${byName[n]}`, t, { profileIds: n === DEMO.login ? ['administrator'] : ['developer'], isActive: true }); };
  await grant('northwind-eu', [DEMO.login, 'ben.carter', 'chloe.diaz', 'dev.patel']);
  await grant('northwind-outlet', [DEMO.login, 'elena.rossi']);
  await grant('fabrikam-training', [DEMO.login, 'dev.patel', 'elena.rossi']);
  await api('PUT', '/api/admin/tenants/northwind-outlet', t, { status: 'Suspended' });
  const { tenantId: _t, defaultAgentName: _n, defaultAgentDisplayName: _d, updatedAt: _u, googleConfigured: _g, gitHubConfigured: _h, ...settings } = await api('GET', '/api/admin/settings', t);
  await api('PUT', '/api/admin/settings', t, { ...settings, selfRegistrationEnabled: false, passwordRegistrationEnabled: false });
  return byName;
}
if (process.argv[1].endsWith('seed1.mjs')) console.log(await seedIdentity());
