// Tool approval as a person sees it: the ops assistant of the base data calls the managed echo tool that requires approval, the chat shows the
// Approve and Deny buttons, the inbox lists the pending call, and the decision resumes (or refuses) the run. Same agent and tool as the
// approvals scenarios of the API harness (lari-demo-ops-assistant, the echo tool with its fixed marker); two model runs in all.
import { callToolPrompt, useEchoTool } from '../../real-tests/lib/helpers.mjs';
import { useFixture } from '../../real-tests/lib/fixtures.mjs';
import { findSessions, lastReplyText, openChat, pickAgent, sendButton, sendMessage, watchReply } from '../lib/chat.mjs';
import { chatPrompt } from '../lib/names.mjs';
import { openPath, settle } from '../lib/ui.mjs';

export const suite = 'approvals';

const NEEDS = ['tool:echo-approval', 'agent:ops-assistant'];

/** Starts the run that pauses for approval and waits for the buttons. */
async function startPausedRun(t, ctx, slug) {
  const reason = ctx.chatUnavailableReason();
  if (reason) t.requiresRealProvider(reason);
  if (ctx.offline) t.requiresRealProvider('these scenarios need a real model: the offline provider cannot follow the prompt');
  const { exposedName, marker } = await useEchoTool(t, ctx, 'approval');
  const agent = await useFixture(t, ctx, 'agent:ops-assistant');
  ctx.reserveModelRun(t);
  const session = await t.open({});
  const { page } = session;
  await openChat(session);
  await pickAgent(page, agent.name);
  const prompt = chatPrompt(slug, callToolPrompt(ctx, exposedName));
  await sendMessage(page, prompt);
  const approve = page.getByRole('button', { name: 'Approve', exact: true });
  await approve.waitFor({ state: 'visible', timeout: 90_000 }).catch(() => {});
  t.must('the chat shows the Approve button while the run waits', await approve.isVisible(), 'no Approve button: the model did not call the tool, or the run failed');
  const found = await ctx.until(async () => (await findSessions(ctx.client, prompt.slice(0, 40)))[0], { timeoutMs: 15_000 });
  if (found) t.addEvidence('sessionId', found.id);
  return { session, page, agent, exposedName, marker, prompt, sessionId: found?.id };
}

export const scenarios = [
  {
    id: 'ui.approvals.approve-in-chat',
    title: 'A tool that needs approval pauses the run: Approve and Deny are shown, the inbox lists the call, Approve resumes the run and the answer cites the tool result',
    needs: NEEDS,
    routes: ['/', '/approvals'],
    async run(t, ctx) {
      const { session, page, exposedName, marker } = await startPausedRun(t, ctx, 'approval-approve');
      const body = await page.locator('body').innerText();
      t.check('the approval is explained in words ("needs your confirmation")', /needs your confirmation/i.test(body), body.slice(-300));
      t.check('Deny is offered next to Approve', await page.getByRole('button', { name: 'Deny', exact: true }).isVisible(), 'no Deny button');
      t.check('the tool is named in the activity', /echo/i.test(body), 'the tool is not named');
      t.check('the composer cannot start another run while the approval is pending', !(await sendButton(page).isVisible()) || await sendButton(page).isDisabled(), 'Send is enabled during a pending approval');

      // The inbox (a second tab of the same browser) lists the pending call.
      const inbox = await session.context.newPage();
      await inbox.goto(session.url('/approvals'), { waitUntil: 'domcontentloaded' });
      await settle(inbox);
      t.check('the Approvals inbox lists the pending call', /pending \(\d+\)/i.test(await inbox.locator('body').innerText()) && !/pending \(0\)/i.test(await inbox.locator('body').innerText()), (await inbox.locator('body').innerText()).slice(0, 200));
      await inbox.close();

      await page.getByRole('button', { name: 'Approve', exact: true }).click();
      const watched = await watchReply(page, { timeoutMs: 150_000 });
      t.must('the run ended after the approval', watched.ended, 'the run did not finish');
      const reply = await lastReplyText(page);
      t.check('the answer cites the marker of the tool result', reply.includes(marker), reply.slice(0, 200));
      t.check('no Approve button is left', (await page.getByRole('button', { name: 'Approve', exact: true }).count()) === 0, 'Approve is still shown');
      await t.noInlineErrors('after approving');

      await openPath(session, '/approvals');
      const history = page.getByRole('tab', { name: /history/i }).or(page.getByText(/^History/)).first();
      await history.click();
      await settle(page);
      const text = await page.locator('body').innerText();
      t.check('the history lists the decision as approved', /approved/i.test(text) && text.toLowerCase().includes('echo'), text.slice(0, 300));
      t.addEvidence('tool', exposedName);
    }
  },
  {
    id: 'ui.approvals.deny-in-chat',
    title: 'Deny in the chat: the tool never runs, the answer does not contain its result, the run ends and the history lists the decision as rejected',
    needs: NEEDS,
    routes: ['/', '/approvals'],
    async run(t, ctx) {
      const { session, page, marker } = await startPausedRun(t, ctx, 'approval-deny');
      await page.getByRole('button', { name: 'Deny', exact: true }).click();
      const watched = await watchReply(page, { timeoutMs: 150_000 });
      t.must('the run ended after the denial', watched.ended, 'the run did not finish');
      const reply = await lastReplyText(page);
      t.check('the answer does not contain the tool result (the tool never ran)', !reply.includes(marker), reply.slice(0, 200));
      t.check('no Approve or Deny button is left', (await page.getByRole('button', { name: 'Approve', exact: true }).count()) === 0 && (await page.getByRole('button', { name: 'Deny', exact: true }).count()) === 0, 'the buttons are still shown');
      t.check('the composer is usable again', await sendButton(page).isVisible(), 'Send is missing');
      await t.noInlineErrors('after denying');
      await openPath(session, '/approvals');
      await page.getByRole('tab', { name: /history/i }).or(page.getByText(/^History/)).first().click();
      await settle(page);
      const text = await page.locator('body').innerText();
      t.check('the history lists the decision as rejected or denied', /reject|denied|deny/i.test(text), text.slice(0, 300));
    }
  }
];
