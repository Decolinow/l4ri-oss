// The chat as a person uses it, with a real provider: send a message to the minimal agent and watch the reply stream, stop a long reply, and manage
// the session list (open, deep link, rename, delete). Messages are tiny and go to the cheapest agent (the cost guard counts them);
// every first message starts with `lari-ui-tmp-` so the session is found, deleted afterwards and swept if a run is stopped.
import { useFixture } from '../../real-tests/lib/fixtures.mjs';
import { cancelButton, composer, findSessions, lastReplyText, openChat, pickAgent, replyContents, sendButton, sendMessage, sessionList, watchReply } from '../lib/chat.mjs';
import { chatPrompt, uiTmpName } from '../lib/names.mjs';
import { confirmDestructive, focusInfo, openPath, settle, visibleDialog } from '../lib/ui.mjs';

export const suite = 'chat';

const MINIMAL = 'agent:minimal';

async function needModel(t, ctx) {
  const reason = ctx.chatUnavailableReason();
  if (reason) t.requiresRealProvider(reason);
  if (ctx.offline) t.requiresRealProvider('these scenarios need a real model: the offline provider cannot follow the prompt');
}

export const scenarios = [
  {
    id: 'ui.chat.send-stream',
    title: 'Send a message to the minimal agent: the reply streams in growing steps, the stop control shows while it runs, the run completes, the session is listed and survives a reload',
    needs: [MINIMAL],
    routes: ['/', '/chat/:sessionId', '/runs/:runId'],
    async run(t, ctx) {
      await needModel(t, ctx);
      const agent = await useFixture(t, ctx, MINIMAL);
      ctx.reserveModelRun(t);
      const session = await t.open({});
      const { page } = session;
      await openChat(session);
      await pickAgent(page, agent.name);
      t.check('the composer shows the chosen agent', (await page.locator('body').innerText()).includes(agent.name), agent.name);
      const prompt = chatPrompt('chat-send', 'write the integers from 1 to 220 separated by single spaces and nothing else.');
      await sendMessage(page, prompt);
      t.check('the composer is cleared after sending', (await composer(page).inputValue()) === '', 'the text is still in the box');
      const watched = await watchReply(page);
      t.must('the run ended (Send is back)', watched.ended, `lengths ${watched.lengths.join(',')}`);
      t.check('the reply streamed in more than one growing step', watched.lengths.filter((length) => length > 0).length >= 2 && watched.lengths.every((length, index, all) => index === 0 || length >= all[index - 1] || length === 0), `lengths ${watched.lengths.join(',')}`);
      t.check('the stop control (Cancel run) was shown while the run worked', watched.sawCancel, 'no Cancel run button was seen');
      const userBubble = page.locator('[aria-label="Your message"] .message__content').last();
      t.check('your message is shown as you typed it', (await userBubble.innerText()).includes(prompt), (await userBubble.innerText()).slice(0, 120));
      const reply = await lastReplyText(page);
      t.check('the reply is the number list, in order, to 220', /^1 2 3 /.test(reply) && /\b219 220\b/.test(reply), reply.slice(0, 80));
      t.check('the stop control is gone and Send is back', (await cancelButton(page).count()) === 0 && await sendButton(page).isVisible(), 'the run still looks busy');
      t.check('the activity card says the run completed', /run completed|complete/i.test(await page.locator('body').innerText()), 'no completion text');
      await t.noInlineErrors('after the run');

      const found = await ctx.until(async () => (await findSessions(ctx.client, prompt.slice(0, 40)))[0], { timeoutMs: 15_000 });
      t.must('the session exists in the API with the first message as its title', Boolean(found), 'no session');
      t.addEvidence('sessionId', found.id);
      t.check('the address names the conversation the chat started (/chat/<id>)', new URL(page.url()).pathname === `/chat/${found.id}`, new URL(page.url()).pathname);
      t.check('the session list shows the conversation', await sessionList(page).getByText(prompt.slice(0, 30), { exact: false }).first().isVisible(), 'not listed');

      // The trace link opens the run the reply came from.
      await page.getByRole('button', { name: /view trace/i }).last().click();
      await settle(page);
      t.check('View trace opens the trace of the run', /\/runs\/[^/]+/.test(new URL(page.url()).pathname), page.url());
      t.check('the trace shows the agent that ran', (await page.locator('body').innerText()).includes(agent.name), 'agent name missing in the trace');

      // The conversation is saved: opening it again shows both messages.
      await openPath(session, `/chat/${encodeURIComponent(found.id)}`);
      await replyContents(page).first().waitFor({ state: 'visible', timeout: 15_000 }).catch(() => {});
      t.check('reopening the conversation shows your message and the same reply', (await page.locator('[aria-label="Your message"] .message__content').last().innerText()).includes(prompt) && (await lastReplyText(page)) === reply, 'history differs');
      t.metric('replyLengths', watched.lengths.slice(0, 20));
    }
  },
  {
    id: 'ui.chat.stop',
    title: 'Stop a long reply with the Cancel run control: the text stops growing, the run reports it was cancelled, the composer is usable again',
    needs: [MINIMAL],
    routes: ['/', '/chat/:sessionId'],
    async run(t, ctx) {
      await needModel(t, ctx);
      const agent = await useFixture(t, ctx, MINIMAL);
      ctx.reserveModelRun(t);
      const session = await t.open({});
      const { page } = session;
      await openChat(session);
      await pickAgent(page, agent.name);
      const prompt = chatPrompt('chat-stop', 'write the integers from 1 to 1500 separated by single spaces and nothing else.');
      await sendMessage(page, prompt);
      await cancelButton(page).waitFor({ state: 'visible', timeout: 30_000 });
      await page.waitForFunction(() => { const list = document.querySelectorAll('[aria-label="Agent response"] .message__content'); return list.length > 0 && list[list.length - 1].innerText.length > 60; }, null, { timeout: 30_000 }).catch(() => {});
      const before = (await lastReplyText(page)).length;
      await cancelButton(page).click();
      await page.getByRole('button', { name: 'Send message' }).waitFor({ state: 'visible', timeout: 60_000 }).catch(() => {});
      await settle(page, { pause: 800 });
      const after = (await lastReplyText(page)).length;
      t.check('Send is back and the stop control is gone', await sendButton(page).isVisible() && (await cancelButton(page).count()) === 0, 'the run still looks busy');
      t.check('the reply is partial: it did not reach the end of the list', after > 0 && !/\b1500\b/.test(await lastReplyText(page)), `${after} characters`);
      t.check('the reply stopped growing after the stop', await (async () => { const first = (await lastReplyText(page)).length; await page.waitForTimeout(1500); return (await lastReplyText(page)).length === first; })(), 'the text kept growing');
      const body = await page.locator('body').innerText();
      t.check('the conversation says the run was cancelled', /cancel/i.test(body), 'no cancelled message');
      t.check('the composer takes the next message (focusable and empty)', await composer(page).isEnabled() && (await composer(page).inputValue()) === '', 'the composer is locked');
      // A run the person stopped is not an error: the activity card carries a neutral "Cancelled" badge, never a red "Failed" one.
      const cancelledBadge = page.locator('[data-tone]').filter({ hasText: /^Cancelled$/ }).first();
      await cancelledBadge.waitFor({ state: 'visible', timeout: 10_000 }).catch(() => {});
      t.check('the activity card shows a Cancelled badge', await cancelledBadge.isVisible(), 'no Cancelled badge in the activity card');
      t.check('the Cancelled badge is neutral (not red, not green)', (await cancelledBadge.getAttribute('data-tone').catch(() => null)) === 'neutral', `tone ${await cancelledBadge.getAttribute('data-tone').catch(() => 'none')}`);
      t.check('no badge says Failed for a run the person cancelled', (await page.locator('[data-tone]').filter({ hasText: /^Failed$/ }).count()) === 0, 'a Failed badge is shown next to "Run cancelled."');
      t.metric('charsBeforeStop', before);
      const found = (await findSessions(ctx.client, prompt.slice(0, 40)))[0];
      if (found) t.addEvidence('sessionId', found.id);
    }
  },
  {
    id: 'ui.chat.sessions',
    title: 'Session list: conversations are listed newest first; opening one loads it and puts its id in the address (reload, Back and Forward keep it, an unknown id says Conversation not found); rename works (dialog, validation, inline error) and delete removes it from the list and the API',
    routes: ['/', '/chat/:sessionId'],
    async run(t, ctx) {
      const { client } = ctx;
      const NAMES = { first: uiTmpName('sessions-first'), second: uiTmpName('sessions-second'), gone: uiTmpName('sessions-gone'), renamed: uiTmpName('sessions-renamed'), goneRenamed: uiTmpName('sessions-gone-renamed') };
      const make = async (title) => (await client.post('/api/lari/sessions', { title }, { expect: [200, 201] })).json;
      const first = await make(NAMES.first);
      await ctx.until(async () => true, { timeoutMs: 1100 });
      const second = await make(NAMES.second);
      await ctx.until(async () => true, { timeoutMs: 1100 });
      const gone = await make(NAMES.gone);
      const created = [first, second, gone];
      ctx.defer('delete the transient conversations', async () => { for (const entry of created) await client.del(`/api/lari/sessions/${entry.id}`); }, { always: true, scenario: true });
      for (const entry of created) t.addEvidence('sessionId', entry.id);
      // The history of a deleted conversation, the rename of one that is gone and an unknown address answer 404, and the browser logs each of them.
      t.allow('console', /404|Error loading messages/i, 'a conversation that was deleted (or never existed) answers 404 to its history and to a rename');
      const session = await t.open({});
      const { page } = session;
      await openChat(session);
      const list = sessionList(page);
      const heading = page.getByRole('heading', { level: 1 });
      await list.getByText(NAMES.gone).first().waitFor({ state: 'visible', timeout: 15_000 }).catch(() => {});
      const titles = await list.locator('a, button, [role="button"], li').evaluateAll((nodes) => nodes.map((node) => (node.innerText || '').trim()).filter(Boolean));
      const at = (title) => titles.findIndex((entry) => entry.includes(title));
      t.check('the three conversations are listed', at(NAMES.first) >= 0 && at(NAMES.second) >= 0 && at(NAMES.gone) >= 0, titles.slice(0, 8).join(' | '));
      t.check('the newer conversation is listed above the older one', at(NAMES.second) >= 0 && at(NAMES.second) < at(NAMES.first), titles.slice(0, 8).join(' | '));

      // Opening a conversation: the address names it (a deep link) and the header shows its title.
      await list.getByText(NAMES.first).first().click();
      await settle(page);
      t.check('opening a conversation from the list puts its id in the address (/chat/<id>)', new URL(page.url()).pathname === `/chat/${first.id}`, new URL(page.url()).pathname);
      t.check('the header shows the title of the conversation', (await heading.first().innerText().catch(() => '')).includes(NAMES.first), await heading.first().innerText().catch(() => 'no h1'));

      // The deep link: a reload loads the same conversation; Back and Forward follow the address.
      await page.reload({ waitUntil: 'domcontentloaded' });
      await settle(page);
      t.check('a reload of /chat/<id> loads the same conversation (its title is in the header)', (await heading.first().innerText().catch(() => '')).includes(NAMES.first), await heading.first().innerText().catch(() => 'no h1'));
      await list.getByText(NAMES.second).first().click();
      await settle(page);
      t.check('opening the second conversation changes the address to its id', new URL(page.url()).pathname === `/chat/${second.id}`, new URL(page.url()).pathname);
      await page.goBack({ waitUntil: 'domcontentloaded' });
      await settle(page);
      t.check('Back returns to the first conversation (address and header)', new URL(page.url()).pathname === `/chat/${first.id}` && (await heading.first().innerText().catch(() => '')).includes(NAMES.first), `${new URL(page.url()).pathname} / ${await heading.first().innerText().catch(() => 'no h1')}`);
      await page.goForward({ waitUntil: 'domcontentloaded' });
      await settle(page);
      t.check('Forward returns to the second conversation (address and header)', new URL(page.url()).pathname === `/chat/${second.id}` && (await heading.first().innerText().catch(() => '')).includes(NAMES.second), `${new URL(page.url()).pathname} / ${await heading.first().innerText().catch(() => 'no h1')}`);

      // An unknown id is not an empty chat: the screen says the conversation was not found and offers a way on.
      await openPath(session, '/chat/00000000-0000-0000-0000-000000000000');
      t.check('an unknown conversation id shows "Conversation not found"', await page.getByText('Conversation not found').first().isVisible(), (await page.locator('main').innerText().catch(() => '')).slice(0, 120));
      t.check('the not-found state offers New conversation', await page.getByRole('button', { name: 'New conversation' }).first().isVisible(), 'no New conversation button');
      await openPath(session, `/chat/${encodeURIComponent(first.id)}`);
      await list.getByText(NAMES.first).first().waitFor({ state: 'visible', timeout: 15_000 }).catch(() => {});

      // Rename: a button on each row opens a one-field dialog; the dialog checks the name before it asks the API.
      const renameButton = (title) => page.getByRole('button', { name: `Rename ${title}` });
      await renameButton(NAMES.first).click();
      let dialog = visibleDialog(page);
      await dialog.waitFor({ state: 'visible' });
      t.check('the rename dialog is titled Rename conversation and starts with the current name', /Rename conversation/.test(await dialog.innerText()) && (await dialog.getByLabel('Name', { exact: true }).inputValue()) === NAMES.first, (await dialog.innerText()).slice(0, 120));
      const save = dialog.getByRole('button', { name: 'Save', exact: true });
      t.check('Save is disabled while the name is unchanged', await save.isDisabled(), 'Save is enabled');
      await dialog.getByLabel('Name', { exact: true }).fill('   ');
      t.check('Save is disabled for a blank name', await save.isDisabled(), 'Save is enabled');
      await dialog.getByLabel('Name', { exact: true }).fill(`${NAMES.renamed}-${'x'.repeat(121)}`);
      t.check('a name over 120 characters shows its limit and cannot be saved', /at most 120 characters/i.test(await dialog.innerText()) && await save.isDisabled(), (await dialog.innerText()).slice(0, 160));
      await dialog.getByLabel('Name', { exact: true }).fill(NAMES.renamed);
      await save.click();
      await dialog.waitFor({ state: 'hidden', timeout: 15_000 }).catch(() => {});
      await settle(page);
      t.check('the dialog closes after a saved rename', !(await visibleDialog(page).isVisible().catch(() => false)), 'the dialog is still open');
      t.check('the list shows the new name and no longer the old one', (await list.getByText(NAMES.renamed).count()) > 0 && (await list.getByText(NAMES.first, { exact: true }).count()) === 0, (await list.innerText().catch(() => '')).slice(0, 160));
      t.check('the header of the open conversation follows the rename', (await heading.first().innerText().catch(() => '')).includes(NAMES.renamed), await heading.first().innerText().catch(() => 'no h1'));
      const stored = await ctx.until(async () => (await findSessions(client, NAMES.renamed))[0], { timeoutMs: 10_000, intervalMs: 500 });
      t.check('the API stores the new title (PATCH /api/lari/sessions/{id})', stored?.id === first.id, stored ? `id ${stored.id}` : 'no session with the new title');
      await page.reload({ waitUntil: 'domcontentloaded' });
      await settle(page);
      t.check('the new name survives a reload', (await list.getByText(NAMES.renamed).count()) > 0, 'the old name is back');

      // The inline error of the dialog: the conversation is deleted behind its back, so the API refuses the rename and the dialog says so and stays open.
      await renameButton(NAMES.gone).click();
      dialog = visibleDialog(page);
      await dialog.waitFor({ state: 'visible' });
      await client.del(`/api/lari/sessions/${gone.id}`);
      await dialog.getByLabel('Name', { exact: true }).fill(NAMES.goneRenamed);
      await dialog.getByRole('button', { name: 'Save', exact: true }).click();
      await dialog.locator('.ant-alert-error').waitFor({ state: 'visible', timeout: 10_000 }).catch(() => {});
      t.check('a refused rename shows the error inside the dialog and keeps it open', await dialog.locator('.ant-alert-error').isVisible().catch(() => false) && await dialog.isVisible(), (await dialog.innerText().catch(() => '')).slice(0, 160));
      t.check('the error says why (the conversation no longer exists, or the API message)', /no longer exists|not found|could not rename/i.test(await dialog.locator('.ant-alert-error').innerText().catch(() => '')), await dialog.locator('.ant-alert-error').innerText().catch(() => 'no alert'));
      await dialog.getByRole('button', { name: 'Cancel' }).click();
      await dialog.waitFor({ state: 'hidden', timeout: 10_000 }).catch(() => {});

      // Keyboard: Escape closes the (untouched) dialog and gives the focus back to the Rename button that opened it.
      await renameButton(NAMES.second).focus();
      await page.keyboard.press('Enter');
      await visibleDialog(page).waitFor({ state: 'visible' });
      await page.keyboard.press('Escape');
      await visibleDialog(page).waitFor({ state: 'hidden', timeout: 5000 }).catch(() => {});
      t.check('Escape closes the rename dialog and the focus returns to its Rename button', !(await visibleDialog(page).isVisible().catch(() => false)) && (await focusInfo(page)).name.includes(`Rename ${NAMES.second}`), JSON.stringify(await focusInfo(page)));

      // Delete with the button of the row: one confirmation that names the conversation.
      await page.getByRole('button', { name: new RegExp(`^Delete ${NAMES.second}`) }).click();
      const confirmation = page.locator('.ant-modal-confirm:visible').last();
      await confirmation.waitFor({ state: 'visible', timeout: 5000 }).catch(() => {});
      t.check('the delete confirmation names the conversation and says it cannot be undone', (await confirmation.innerText().catch(() => '')).includes(NAMES.second) && /cannot be undone/i.test(await confirmation.innerText().catch(() => '')), (await confirmation.innerText().catch(() => '')).slice(0, 160));
      await confirmDestructive(page);
      await settle(page);
      await ctx.until(async () => (await list.getByText(NAMES.second).count()) === 0, { timeoutMs: 10_000 });
      t.check('the deleted conversation is no longer listed', (await list.getByText(NAMES.second).count()) === 0, 'still listed');
      t.check('the renamed conversation is still listed', (await list.getByText(NAMES.renamed).count()) > 0, 'both disappeared');
      const missing = await client.get(`/api/lari/sessions/${second.id}/history`);
      t.check('the API no longer has the deleted conversation', missing.status === 404 || missing.status === 403 || (await findSessions(client, NAMES.second)).length === 0, `HTTP ${missing.status}`);
      await openPath(session, `/chat/${encodeURIComponent(second.id)}`);
      t.check('opening the deleted conversation by its address says "Conversation not found" and does not show its title', await page.getByText('Conversation not found').first().isVisible() && !(await heading.first().innerText().catch(() => '')).includes(NAMES.second), (await page.locator('main').innerText().catch(() => '')).slice(0, 120));
    }
  }
];
