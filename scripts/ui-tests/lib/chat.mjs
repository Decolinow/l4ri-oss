// What a person does in the chat: open it, choose an agent, type and send, watch the reply stream, stop it. The selectors are the roles and
// accessible names of the console (Message, Send message, Cancel run, Choose agent, Agent response), not class names.
import { openPath, settle } from './ui.mjs';

export const composer = (page) => page.getByRole('textbox', { name: 'Message' });
export const sendButton = (page) => page.getByRole('button', { name: 'Send message' });
export const cancelButton = (page) => page.getByRole('button', { name: 'Cancel run' });
export const replies = (page) => page.locator('[aria-label="Agent response"]');
const CONTENT = '.message__content';
export const replyContents = (page) => page.locator(`[aria-label="Agent response"] ${CONTENT}`);
export const sessionList = (page) => page.getByRole('navigation', { name: 'Recent conversations' });

/** Opens a new conversation (the chat home). */
export async function openChat(session) {
  await openPath(session, '/');
  await composer(session.page).waitFor({ state: 'visible' });
}

/** Chooses an agent in the composer by its name (the selector is a combobox that lists the enabled agents). */
export async function pickAgent(page, name) {
  await page.getByRole('combobox', { name: 'Choose agent' }).click();
  await page.getByRole('option', { name, exact: true }).click();
}

/** Types the message and sends it with the button. */
export async function sendMessage(page, text) {
  await composer(page).fill(text);
  await sendButton(page).click();
}

/** Samples the length of the newest reply every `everyMs` until the run ends (Send is back) or the time is up; returns what was seen. */
export async function watchReply(page, { everyMs = 250, timeoutMs = 120_000, onSample } = {}) {
  const lengths = [];
  let sawCancel = false;
  const started = Date.now();
  while (Date.now() - started < timeoutMs) {
    const state = await page.evaluate(() => {
      const list = document.querySelectorAll('[aria-label="Agent response"] .message__content');
      const last = list[list.length - 1];
      return { length: last ? last.innerText.length : 0, cancel: Boolean(document.querySelector('[aria-label="Cancel run"]')), send: Boolean(document.querySelector('[aria-label="Send message"]')) };
    });
    if (state.cancel) sawCancel = true;
    if (lengths[lengths.length - 1] !== state.length) lengths.push(state.length);
    if (onSample) await onSample(state, lengths);
    if (state.send && !state.cancel && (sawCancel || Date.now() - started > 3000)) break;
    await page.waitForTimeout(everyMs);
  }
  await settle(page, { pause: 400 });
  return { lengths, sawCancel, ended: Date.now() - started < timeoutMs };
}

/** The text of the newest reply. */
export async function lastReplyText(page) {
  const count = await replyContents(page).count();
  return count ? (await replyContents(page).nth(count - 1).innerText()).trim() : '';
}

/** The chat session of the account whose title starts with `prefix` (the title is the start of the first message), newest first. */
export async function findSessions(client, prefix) {
  const response = await client.get('/api/lari/sessions');
  const rows = Array.isArray(response.json) ? response.json : [];
  return rows.filter((row) => String(row.title ?? '').startsWith(prefix)).sort((a, b) => String(b.createdAt).localeCompare(String(a.createdAt)));
}
