// Memory in the console: the memory templates (create, edit, delete a transient policy in the dialog) and the user memories (a fact the docs
// assistant of the base data saves in a chat shows in Memory, User memories with its user and agent, and is deleted from there). The chat turn
// is one short model run; the memory carries the marker `lari-ui-tmp-memory` so it is found, deleted afterwards and swept if a run is stopped.
import { useFixture } from '../../real-tests/lib/fixtures.mjs';
import { clip } from '../../real-tests/lib/util.mjs';
import { findSessions, lastReplyText, openChat, pickAgent, sendMessage, watchReply } from '../lib/chat.mjs';
import { uiTmpName } from '../lib/names.mjs';
import { confirmDestructive, openPath, settle, visibleDialog } from '../lib/ui.mjs';

export const suite = 'memory';

const POLICY = uiTmpName('memory-policy');
const MARKER = uiTmpName('memory');

const policies = async (client) => ((await client.get('/api/admin/memory/policies')).json ?? []);
const memoriesOf = async (client) => ((await client.get('/api/lari/memories')).json ?? []).filter((entry) => String(entry.excerpt ?? '').includes(MARKER));

export const scenarios = [
  {
    id: 'ui.memory.templates',
    title: 'Memory templates: create a transient policy in the dialog, see it listed, edit its description, delete it from the row menu',
    routes: ['/admin/memory'],
    async run(t, ctx) {
      const { client } = ctx;
      for (const left of (await policies(client)).filter((entry) => entry.name === POLICY)) await client.del(`/api/admin/memory/policies/${left.id}`);
      ctx.defer(`delete memory policy ${POLICY}`, async () => { for (const entry of (await policies(client)).filter((item) => item.name === POLICY)) await client.del(`/api/admin/memory/policies/${entry.id}`); }, { scenario: true });
      const session = await t.open({});
      const { page } = session;
      await openPath(session, '/admin/memory');
      await page.getByRole('tab', { name: 'Templates' }).click();
      await settle(page);
      await page.getByRole('button', { name: 'New policy' }).click();
      const dialog = visibleDialog(page);
      await dialog.waitFor({ state: 'visible' });
      t.check('Save is disabled while the name is empty', await dialog.getByRole('button', { name: 'Save memory policy' }).isDisabled(), 'the Save button is enabled without a name');
      await dialog.getByLabel('Name', { exact: true }).fill(POLICY);
      await dialog.getByLabel('Description').fill('UI validation policy. Safe to delete.');
      await dialog.getByRole('button', { name: 'Save memory policy' }).click();
      await dialog.waitFor({ state: 'hidden', timeout: 15_000 }).catch(() => {});
      await settle(page);
      const created = (await policies(client)).find((entry) => entry.name === POLICY);
      t.must('the dialog created the policy (it exists in the API)', Boolean(created), 'not created');
      t.addEvidence('policyId', created.id);
      const row = page.getByRole('row', { name: new RegExp(POLICY) }).first();
      t.check('the policy is listed with its description', await row.isVisible() && (await row.innerText()).includes('UI validation policy'), (await row.innerText().catch(() => '')).slice(0, 160));
      await t.noInlineErrors('after creating the policy');

      await page.getByRole('button', { name: `Edit ${POLICY}`, exact: true }).click();
      const editor = visibleDialog(page);
      await editor.waitFor({ state: 'visible' });
      t.check('the editor shows the saved name and description', (await editor.getByLabel('Name', { exact: true }).inputValue()) === POLICY && (await editor.getByLabel('Description').inputValue()).includes('UI validation policy'), 'fields differ');
      await editor.getByLabel('Description').fill('UI validation policy, edited.');
      await editor.getByRole('button', { name: 'Save memory policy' }).click();
      await editor.waitFor({ state: 'hidden', timeout: 15_000 }).catch(() => {});
      await ctx.until(async () => (await policies(client)).find((entry) => entry.name === POLICY)?.description?.includes('edited'), { timeoutMs: 10_000, intervalMs: 500 });
      t.check('the edit is saved (the API returns the new description)', Boolean((await policies(client)).find((entry) => entry.name === POLICY)?.description?.includes('edited')), 'description unchanged');
      await settle(page);
      t.check('the list shows the edited description', (await page.getByRole('row', { name: new RegExp(POLICY) }).first().innerText()).includes('edited'), 'list not refreshed');

      await page.getByRole('button', { name: `More actions for ${POLICY}` }).click();
      await page.getByRole('menuitem', { name: /delete/i }).click();
      const asked = await confirmDestructive(page);
      t.note(asked ? `the console asked for a confirmation (${asked}) before deleting` : 'the console deleted without asking for a confirmation');
      await ctx.until(async () => !(await policies(client)).some((entry) => entry.name === POLICY), { timeoutMs: 15_000, intervalMs: 500 });
      t.check('the policy is deleted in the API', !(await policies(client)).some((entry) => entry.name === POLICY), 'still there');
      await ctx.until(async () => (await page.getByRole('row', { name: new RegExp(POLICY) }).count()) === 0, { timeoutMs: 10_000, intervalMs: 500 });
      t.check('the policy is gone from the list', (await page.getByRole('row', { name: new RegExp(POLICY) }).count()) === 0, 'still listed');
    }
  },
  {
    id: 'ui.memory.user-memories',
    title: 'User memories: a fact the assistant saves in a chat is listed in Memory with its user and agent, can be found by its excerpt and is deleted from the screen',
    needs: ['agent:docs-assistant', 'memory-policy:docs'],
    routes: ['/', '/admin/memory'],
    async run(t, ctx) {
      const { client } = ctx;
      const reason = ctx.chatUnavailableReason();
      if (reason) t.requiresRealProvider(reason);
      if (ctx.offline) t.requiresRealProvider('the assistant must decide to call save_memory: the offline provider cannot');
      const agent = await useFixture(t, ctx, 'agent:docs-assistant');
      ctx.defer('delete the memories of the UI test', async () => { for (const entry of await memoriesOf(client)) await client.del(`/api/lari/memories/${entry.id}`); }, { always: true, scenario: true });
      for (const left of await memoriesOf(client)) await client.del(`/api/lari/memories/${left.id}`);

      const session = await t.open({});
      const { page } = session;
      let saved = [];
      for (let attempt = 1; attempt <= 2 && saved.length === 0; attempt++) {
        ctx.reserveModelRun(t);
        await openChat(session);
        await pickAgent(page, agent.name);
        const prompt = `${MARKER}: please remember this for later: the codename of my UI test project is ${MARKER}-teal.`;
        await sendMessage(page, prompt);
        const watched = await watchReply(page, { timeoutMs: 150_000 });
        t.must('the chat turn ended', watched.ended, 'the run did not finish');
        const found = await ctx.until(async () => (await findSessions(client, prompt.slice(0, 40)))[0], { timeoutMs: 10_000 });
        if (found) t.addEvidence('sessionId', found.id);
        saved = await ctx.until(async () => { const list = await memoriesOf(client); return list.length ? list : null; }, { timeoutMs: 20_000, intervalMs: 1000 }) ?? [];
        if (saved.length === 0) t.note(`attempt ${attempt}: the assistant did not save a memory (a model decision): ${clip(await lastReplyText(page), 120)}`);
      }
      if (saved.length === 0) t.skip('the assistant did not call save_memory in two attempts (a model decision, not a screen fault)');
      t.addEvidence('memoryId', saved[0].id);

      await openPath(session, '/admin/memory');
      await page.getByRole('tab', { name: 'User memories' }).click();
      await settle(page);
      await page.getByRole('searchbox', { name: 'Search memory excerpts' }).fill(MARKER);
      await page.keyboard.press('Enter');
      const row = page.getByRole('row', { name: new RegExp(MARKER) }).first();
      await row.waitFor({ state: 'visible', timeout: 15_000 }).catch(() => {});
      t.must('the memory is listed after searching its excerpt', await row.isVisible(), (await page.locator('main').innerText()).slice(-300));
      const text = await row.innerText();
      t.check('the row names the user, the agent and a tier', (text.includes(ctx.me.displayName ?? '') || text.includes(ctx.me.userName ?? '')) && text.includes(agent.name) && /full ?text|vector|graph/i.test(text), clip(text, 200));
      // Earlier runs may have left a memory that matches the marker too, so the count is compared with the rows shown (a memory can match through text beyond its excerpt), not with 1.
      const shown = (await page.getByRole('row').count()) - 1; // every row but the header
      t.check('the count says how many memories match', shown >= 1 && new RegExp(`\\b${shown} memor(y|ies)\\b`).test(await page.locator('main').innerText()), `rows ${shown}`);

      await row.getByRole('checkbox').check();
      const deleteSelected = page.getByRole('button', { name: /Delete (\d+ )?selected/ });
      t.check('Delete 1 selected is offered once a row is ticked', await deleteSelected.isEnabled(), 'still disabled');
      await deleteSelected.click();
      t.check('the console asks for a confirmation before deleting', Boolean(await confirmDestructive(page)), 'deleted without a confirmation');
      await ctx.until(async () => (await memoriesOf(client)).length === 0, { timeoutMs: 20_000, intervalMs: 1000 });
      t.check('the memory is deleted in the API', (await memoriesOf(client)).length === 0, 'still there');
      await ctx.until(async () => (await page.getByRole('row', { name: new RegExp(MARKER) }).count()) === 0, { timeoutMs: 10_000, intervalMs: 500 });
      t.check('the memory is gone from the screen', (await page.getByRole('row', { name: new RegExp(MARKER) }).count()) === 0, 'still listed');
      await t.noInlineErrors('after deleting');
    }
  },
  {
    id: 'ui.memory.graph',
    title: 'Memory graph: the Graph tab draws the memory map of the signed-in user, switches to entities (an explained empty state when the extraction is off or no graph store exists) and to the list view',
    routes: ['/admin/memory'],
    async run(t, ctx) {
      const session = await t.open({});
      const { page } = session;
      await openPath(session, '/admin/memory');
      await page.getByRole('tab', { name: 'Graph' }).click();
      await settle(page);

      // Map mode needs no extraction: it is drawn from the memory audit store. A user with no memory sees the empty state instead.
      const canvas = page.getByRole('group', { name: 'Memory graph' });
      const emptyMap = page.getByText('No memories yet');
      await canvas.or(emptyMap).first().waitFor({ state: 'visible', timeout: 15_000 }).catch(() => {});
      t.check('the map shows the graph or says there are no memories', (await canvas.isVisible()) || (await emptyMap.isVisible()), (await page.locator('main').innerText()).slice(-300));
      t.check('the mode switch offers the two modes', (await page.getByText('Memory map').count()) > 0 && (await page.getByText('Entities and relations').count()) > 0, 'a mode is missing');

      await page.getByText('Entities and relations').click();
      await settle(page);
      const entities = page.getByRole('group', { name: 'Memory graph' });
      const emptyEntities = page.getByText('No entities yet');
      const unavailable = page.getByText(/graph_store_unavailable|No graph storage module/i);
      await entities.or(emptyEntities).or(unavailable).first().waitFor({ state: 'visible', timeout: 15_000 }).catch(() => {});
      t.check('the entities view shows the graph, or an empty state that names the cause', (await entities.isVisible()) || (await emptyEntities.isVisible()) || (await unavailable.count()) > 0, (await page.locator('main').innerText()).slice(-300));

      await page.getByText('Memory map', { exact: true }).click();
      await settle(page);
      await page.getByText('List', { exact: true }).click();
      await settle(page);
      t.check('the list view offers the nodes as a table', (await page.getByRole('table', { name: 'Graph nodes' }).count()) > 0 || (await page.getByText('No memories yet').isVisible()), (await page.locator('main').innerText()).slice(-300));
      await t.noInlineErrors('after the graph views');
    }
  },
  {
    id: 'ui.memory.graph-policy',
    title: 'Memory graph policy: the Memory policy screen offers the section "Memory graph extraction" (tenant switch, extraction and verification provider and model, mode, minimum confidence) and the Graph tab shows the effective provider and model or why the extraction is off',
    routes: ['/admin/memory'],
    async run(t, ctx) {
      const session = await t.open({});
      const { page } = session;
      await openPath(session, '/admin/memory');
      await page.getByRole('tab', { name: 'Governance' }).click().catch(() => {});
      await settle(page);

      const section = page.getByText('Memory graph extraction', { exact: true });
      await section.first().waitFor({ state: 'visible', timeout: 15_000 }).catch(() => {});
      t.check('the tenant memory policy has the section "Memory graph extraction"', (await section.count()) > 0, (await page.locator('main').innerText()).slice(-300));
      for (const label of ['Extraction for this tenant', 'Extraction provider', 'Extraction model', 'Verification provider', 'Verification model', 'Verification mode', 'Minimum confidence']) {
        t.check(`the section offers "${label}"`, (await page.getByLabel(label, { exact: true }).count()) > 0, label);
      }
      t.check('the section says that the host switch is the master switch', (await page.getByText(/Memory:Graph:Enabled/).count()) > 0, 'the host switch is not mentioned');

      // The tab shows either the effective settings (extraction on) or the reason it is off (host or tenant policy); nothing is changed here.
      await page.getByRole('tab', { name: 'Graph' }).click();
      await settle(page);
      const effective = page.getByLabel('Effective extraction settings');
      const off = page.getByText(/extraction is off|switched off in the memory policy/i);
      await effective.or(off).first().waitFor({ state: 'visible', timeout: 15_000 }).catch(() => {});
      t.check('the Graph tab shows the effective extraction settings or the reason the extraction is off', (await effective.count()) > 0 || (await off.count()) > 0, (await page.locator('main').innerText()).slice(-300));
      await t.noInlineErrors('after the memory graph policy views');
    }
  }
];
