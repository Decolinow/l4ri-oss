// Stage 6 (after the chat scenes that use returns-specialist): memory template, budgets, and the blocked state.
 import { api as rawApi, tokenFor, DEMO } from './lib.mjs'; import { login } from './seed1.mjs';
const api = async (...a) => { try { return await rawApi(...a); } catch (e) { console.log('ERR', e.message.slice(0, 300)); return {}; } };
export async function seedBudgets() {
  const t = await login(DEMO.login);
  const users = Object.fromEntries((await api('GET', '/api/admin/users', t)).map(u => [u.userName, u.userId]));
  const agents = Object.fromEntries((await api('GET', '/api/admin/agents', t)).map(a => [a.name, a.id]));
  const b = (o) => api('POST', '/api/admin/budgets', t, { userId: null, agentId: null, alertThreshold: 0.8, isActive: true, currency: 'USD', period: 'Monthly', ...o });
  await b({ limitType: 'Currency', limit: 5 });
  await b({ limitType: 'Tokens', limit: 50000, maxTokensTotal: 50000, userId: users['ben.carter'], currency: 'USD' });
  await b({ limitType: 'Currency', limit: 2, agentId: agents['support-assistant'] });
  const blocked = await b({ limitType: 'Tokens', limit: 100000, maxTokensTotal: 100000, agentId: agents['returns-specialist'] });
  const prog = await api('GET', '/api/admin/budgets/progress', t);
  const mine = (prog.budgets ?? prog.items ?? prog).find(x => x.agentId === agents['returns-specialist']);
  const used = mine.currentSpend; console.log('used', used);
  await api('PUT', `/api/admin/budgets/${blocked.id ?? mine.budgetId ?? mine.id}`, t, { userId: null, agentId: agents['returns-specialist'], limitType: 'Tokens', limit: Math.round(used) + 60, maxTokensTotal: Math.round(used) + 60, period: 'Monthly', alertThreshold: 0.8, isActive: true, currency: 'USD' });
  const ct = await tokenFor('chloe.diaz');
  await api('POST', '/api/lari/runs', ct, { agentName: 'returns-specialist', input: 'Do you also refund the shipping costs of order NW-10482?' });
  await new Promise(r => setTimeout(r, 3000));
  const p2 = await api('GET', '/api/admin/budgets/progress', t);
  console.log(JSON.stringify((p2.budgets ?? p2.items ?? p2).map(x => [x.limitType, x.limit, x.currentSpend, x.wouldBlockNextCall, x.blockingReason])));
}
if (process.argv[1].endsWith('seed6.mjs')) await seedBudgets();
