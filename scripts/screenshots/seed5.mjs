// Stage 5: decisions, so that Approvals > History has content and some requests stay pending.
 import { api as rawApi, DEMO } from './lib.mjs'; import { login } from './seed1.mjs';
const api = async (...a) => { try { return await rawApi(...a); } catch (e) { console.log('ERR', e.message.slice(0, 300)); return {}; } };
const sleep = (ms) => new Promise(r => setTimeout(r, ms));
export async function seedDecisions() {
  const ada = await login(DEMO.login);
  const pending = (await api('GET', '/api/lari/approvals/pending', ada)).items;
  const find = (needle) => pending.find(i => (i.argumentsSummary ?? '').includes(needle));
  const ok = find('NW-10399'), no = find('NW-10301');
  console.log(pending.map(p => p.argumentsSummary));
  await api('POST', `/api/lari/runs/${ok.runId}/approvals/${ok.toolCallId}/approve`, ada, {});
  await api('POST', `/api/lari/runs/${no.runId}/approvals/${no.toolCallId}/reject`, ada, { reason: 'The 30-day return window had passed (45 days). Offer store credit instead.' });
  const bg = (await api('GET', '/api/lari/approvals/background', ada)).items;
  const b = (n) => bg.find(i => (i.argumentsSummary ?? '').includes(n));
  await api('POST', `/api/lari/approvals/background/${b('NW-10479').id}/approve`, ada, {});
  await api('POST', `/api/lari/approvals/background/${b('NW-10455').id}/deny`, ada, { reason: 'Tracking number is not valid yet; the carrier has not scanned the parcel.' });
  await api('POST', `/api/lari/approvals/background/${b('NW-10388').id}/approve`, ada, {});
  await api('POST', '/api/admin/memory/policies', ada, { name: 'Support conversations', description: 'Keeps preferences and facts about customers for support agents.', config: { Strategy: 'ReciprocalRankFusion', FinalTopK: 5, AutoInjectIntoContext: true } });
  await sleep(6000);
  const after = await api('GET', '/api/lari/approvals/background', ada);
  return after.items.map(i => i.argumentsSummary + ' -> ' + i.status + ' ' + (i.error ?? '').slice(0, 80));
}
if (process.argv[1].endsWith('seed5.mjs')) console.log(await seedDecisions());
