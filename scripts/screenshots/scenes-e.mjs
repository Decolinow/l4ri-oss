// Scenes, part E: the run history with its filters (desktop, phone drawer, search) and the all-users runs screen of Governance. They read the live stack and create nothing.
// The filters live in the URL query of the screen, so a scene opens the screen with the filter applied; the agent is found by name in the API.
import { shot, fit, settle, api, tokenFor, DEMO } from './lib.mjs';
import { open } from './scenes-b.mjs';

// On the synthetic host (seed1.mjs to seed7.mjs) the demo agents of the live stack do not exist: the support assistant and its plain question stand in for them.
const SYNTHETIC = { 'lari-demo-docs-assistant': 'support-assistant', 'lari-demo-ops-assistant': 'support-assistant' };
let synthetic = false;
const agentId = async (name) => {
  const token = await tokenFor(DEMO.login);
  const list = await api('GET', '/api/admin/agents?pageSize=200', token);
  const agents = list.items ?? list;
  let item = agents.find((a) => a.name === name);
  synthetic = false;
  if (!item && SYNTHETIC[name]) { item = agents.find((a) => a.name === SYNTHETIC[name]); synthetic = true; }
  if (!item) throw new Error('agent not found: ' + name);
  return item.id;
};
/** The first words of the message to search for: the question of the live stack or, on the synthetic host, the plain question that the seed asked. */
const words = (live) => (synthetic ? 'How' : live);

export const scenes = {
  // desktop: the filter bar with one agent chosen and one state, the chips, the sort and the count line
  // (the stack also holds the short test runs of the real tests; the documentation assistant's questions are searched by their first word so that the list shows the questions a person asked)
  async 'runs-history'({ browser }) {
    const id = await agentId('lari-demo-docs-assistant');
    const p = await open(browser, `/runs?agent=${id}&state=Completed`, { wait: 3000 });
    const box = p.getByLabel('Search runs'); await box.fill(words('Which')); await box.press('Enter'); await settle(p, 2000);
    await fit(p, { max: 1500 }); await shot(p, 'runs-history'); await p.context().close();
  },
  // desktop: a search by the first words of the message (the operations assistant answers the on-call question for the triage agent: the delegated-run badge)
  async 'runs-history-search'({ browser }) {
    const id = await agentId('lari-demo-ops-assistant');
    const p = await open(browser, `/runs?agent=${id}`, { wait: 2500 });
    const box = p.getByLabel('Search runs'); await box.fill(words('What is the on-call')); await box.press('Enter'); await settle(p, 2000);
    await fit(p, { max: 1500 }); await shot(p, 'runs-history-search'); await p.context().close();
  },
  // phone: the Filters drawer with a state filter applied
  async 'runs-history-phone'({ browser }) {
    const p = await open(browser, '/runs?state=Completed', { width: 390, height: 844, wait: 3000 });
    await p.getByRole('button', { name: /Filters/ }).first().click(); await p.waitForTimeout(1200);
    await shot(p, 'runs-history-phone'); await p.context().close();
  },
  // the all-users runs screen (Administration, Governance, Runs): needs the permission lari.runs.read_all on the signed-in administrator
  async 'admin-runs'({ browser }) {
    const id = await agentId('lari-demo-docs-assistant'); // the demo agent's runs: the stack also holds the short runs of the test scenarios
    const p = await open(browser, `/admin/runs?agent=${id}`, { wait: 3000, height: 1000 });
    const box = p.getByLabel('Search runs'); await box.fill(words('What')); await box.press('Enter'); await settle(p, 2000); // questions only: no memory-writing test prompts
    await fit(p, { max: 1700 }); await shot(p, 'admin-runs'); await p.context().close();
  },
};
