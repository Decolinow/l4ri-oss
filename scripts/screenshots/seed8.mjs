// Stage 8: the administrator's own runs, so that Agent Runs (a user sees only their own runs) and Governance > Runs have a history to show.
// Plain questions to the shop's agents; the offline local-echo model answers them at once. Run after seed3.mjs (the agents) and before seed6.mjs.
import { api as rawApi, DEMO, tokenFor } from './lib.mjs';
const api = async (...a) => { try { return await rawApi(...a); } catch (e) { console.log('ERR', e.message.slice(0, 300)); return {}; } };
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
export const QUESTIONS = [
  ['support-assistant', 'How long does standard delivery take to Lisbon?'],
  ['support-assistant', 'How do I return a pair of boots that I wore once?'],
  ['support-assistant', 'What does the shop do when a parcel arrives damaged?'],
  ['product-specialist', 'Which boot size fits a wide foot best?'],
  ['product-specialist', 'How do I care for a waxed jacket?'],
  ['shipping-specialist', 'How long does express delivery take to Porto?'],
  ['shipping-specialist', 'What carrier delivers parcels over 2 kg?'],
  ['support-assistant', 'Which payment methods does the shop accept?'],
];
export async function seedOwnRuns() {
  const t = await tokenFor(DEMO.login);
  for (const [agentName, input] of QUESTIONS) { await api('POST', '/api/lari/runs', t, { agentName, input }); await sleep(900); }
}
if (process.argv[1].endsWith('seed8.mjs')) await seedOwnRuns();
