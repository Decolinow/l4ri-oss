// Sign-in through the real form: a valid account, a wrong password and the second step of multi-factor sign-in. The accounts are the stable
// transient accounts of the UI tests (`lari-ui-tmp-...`, Viewer role): created when missing, deactivated again when the scenario ends.
import { ensureAccount, passwordOf } from '../../real-tests/lib/accounts.mjs';
import { freshCode } from '../../real-tests/lib/totp.mjs';
import { redactor } from '../../real-tests/lib/util.mjs';
import { settle } from '../lib/ui.mjs';
import { uiTmpName } from '../lib/names.mjs';

export const suite = 'auth';

const ACCOUNTS = { signin: uiTmpName('signin'), mfa: uiTmpName('mfa') };
const FORM = { identifierField: 'Username or email', passwordField: 'Password', submit: /sign in to lari/i, codeField: 'MFA code' };

/** Fills the sign-in form the way a person does and submits it with the button. */
export async function signInForm(page, identifier, password) {
  await page.getByLabel(FORM.identifierField).fill(identifier);
  await page.getByLabel(FORM.passwordField).fill(password);
  await page.getByRole('button', { name: FORM.submit }).click();
}

const accountMenu = (page) => page.getByRole('button', { name: /^Account menu for/ });

export const scenarios = [
  {
    id: 'ui.auth.sign-in-valid',
    title: 'Sign in with a valid account: the chat shell opens, the account menu names the user, sign out returns to the form',
    routes: ['/'],
    async run(t, ctx) {
      const name = ACCOUNTS.signin;
      await ensureAccount(t, ctx, name);
      const session = await t.open({ token: null });
      const { page } = session;
      await page.goto(session.url('/'), { waitUntil: 'domcontentloaded' });
      await settle(page);
      t.check('an anonymous visit shows the sign-in form', await page.getByRole('button', { name: FORM.submit }).isVisible(), 'no sign-in button');
      t.check('the password field hides what is typed', (await page.getByLabel(FORM.passwordField).first().getAttribute('type')) === 'password', 'type is not password');

      await signInForm(page, name, passwordOf(ctx, name));
      await accountMenu(page).waitFor({ state: 'visible', timeout: 20_000 }).catch(() => {});
      await settle(page);
      t.must('the account menu appears after the sign-in', await accountMenu(page).isVisible(), 'still on the sign-in form');
      t.check('the account menu names the signed-in user', (await accountMenu(page).getAttribute('aria-label'))?.includes(name), await accountMenu(page).getAttribute('aria-label'));
      t.check('the chat composer is shown', await page.getByRole('textbox', { name: /message/i }).first().isVisible(), 'no composer');
      t.check('the path is the chat home', new URL(page.url()).pathname === '/', page.url());
      await t.noInlineErrors('after sign-in');
      // A viewer has no Administration entry in the account menu.
      await accountMenu(page).click();
      await page.getByRole('menuitem', { name: 'Sign out' }).waitFor({ state: 'visible', timeout: 5000 }).catch(() => {});
      t.check('the account menu offers Preferences and Sign out', await page.getByRole('menuitem', { name: 'Preferences' }).isVisible() && await page.getByRole('menuitem', { name: 'Sign out' }).isVisible(), 'menu entries missing');
      t.check('a Viewer is not offered Administration', (await page.getByRole('menuitem', { name: 'Administration' }).count()) === 0, 'Administration is offered');

      await page.getByRole('menuitem', { name: 'Sign out' }).click();
      await page.getByRole('button', { name: FORM.submit }).waitFor({ state: 'visible', timeout: 15_000 }).catch(() => {});
      t.check('sign out returns to the sign-in form', await page.getByRole('button', { name: FORM.submit }).isVisible(), 'no sign-in form after sign out');
      const token = await page.evaluate(() => sessionStorage.getItem('lari.access_token'));
      t.check('sign out clears the token of the tab', !token, 'a token is still stored');
      await page.goto(session.url('/preferences'), { waitUntil: 'domcontentloaded' });
      await settle(page);
      t.check('after sign out a protected route asks for the sign-in again', await page.getByRole('button', { name: FORM.submit }).isVisible(), 'preferences opened without a session');
    }
  },
  {
    id: 'ui.auth.sign-in-wrong-password',
    title: 'A wrong password shows an error message, keeps the form, and does not sign in',
    routes: ['/'],
    async run(t, ctx) {
      const name = ACCOUNTS.signin;
      await ensureAccount(t, ctx, name);
      // The browser logs every refused request as a console error: the 401 of this scenario is the thing under test.
      t.allow('console', { status: undefined, url: /\/api\/auth\/login/, text: /401|Unauthorized/i }, 'the wrong password is answered with HTTP 401');
      t.allow('console', /Failed to load resource.*(401|403|429)/i, 'a refused sign-in is logged by the browser');
      const session = await t.open({ token: null });
      const { page } = session;
      await page.goto(session.url('/'), { waitUntil: 'domcontentloaded' });
      await settle(page);
      await signInForm(page, name, `${passwordOf(ctx, name)}-wrong`);
      const alert = page.locator('.ant-alert-error').first();
      await alert.waitFor({ state: 'visible', timeout: 15_000 }).catch(() => {});
      const message = ((await alert.innerText().catch(() => '')) || '').trim();
      t.must('an error message is shown', message.length > 0, 'no inline error after a wrong password');
      t.check('the message says the sign-in failed (no account details leak)', /invalid|incorrect|wrong|failed|credentials|not recogni/i.test(message) && !new RegExp(name, 'i').test(message), message);
      t.addEvidence('message', message.slice(0, 80));
      t.check('the sign-in form is still shown', await page.getByRole('button', { name: FORM.submit }).isVisible(), 'the form is gone');
      t.check('no account menu appears', (await accountMenu(page).count()) === 0, 'signed in with a wrong password');
      const token = await page.evaluate(() => sessionStorage.getItem('lari.access_token'));
      t.check('no token is stored', !token, 'a token is stored');
      const typed = `${passwordOf(ctx, name)}-wrong`;
      t.check('the typed password is neither in the address nor in the visible text', !page.url().includes(typed) && !(await page.locator('body').innerText()).includes(typed), 'the password is shown or sent in the address');
    }
  },
  {
    id: 'ui.auth.mfa-challenge',
    title: 'Multi-factor sign-in: the code step appears, a wrong code is refused, the right TOTP code signs in (transient account, own TOTP)',
    routes: ['/'],
    async run(t, ctx) {
      const { client } = ctx;
      const name = ACCOUNTS.mfa;
      await ensureAccount(t, ctx, name);
      const password = passwordOf(ctx, name);
      const first = await client.post('/api/auth/login', { tenantId: ctx.client.tenant, identifier: name, password }, { auth: false });
      if (first.json?.mfaRequired) t.skip(`the transient account ${name} still has multi-factor sign-in on from a stopped run and its secret is not known: disable it in the console`);
      t.must('the account signs in through the API without a second factor at first', Boolean(first.json?.accessToken), `HTTP ${first.status}`);
      const own = { token: first.json.accessToken };
      let secret = null;
      ctx.defer(`disable multi-factor sign-in of ${name}`, async () => {
        if (!secret) return;
        const signed = await client.post('/api/auth/login', { tenantId: client.tenant, identifier: name, password }, { auth: false });
        if (signed.json?.mfaRequired) {
          const verified = await client.post('/api/auth/mfa/verify', { mfaChallengeCode: signed.json.mfaChallengeCode, code: await freshCode(secret) }, { auth: false });
          if (verified.json?.accessToken) await client.post('/api/auth/mfa/disable', { code: await freshCode(secret) }, { token: verified.json.accessToken });
        }
      }, { always: true, scenario: true });
      const enroll = await client.post('/api/auth/mfa/enroll', {}, own);
      t.must('the account enrolls (HTTP 200 with a TOTP secret)', enroll.status === 200 && Boolean(enroll.json?.secret), `HTTP ${enroll.status}`);
      secret = enroll.json.secret;
      redactor.add(secret);
      const confirmed = await client.post('/api/auth/mfa/enroll/confirm', { code: await freshCode(secret) }, own);
      t.must('the enrollment is confirmed', confirmed.status === 200, `HTTP ${confirmed.status}`);
      for (const code of confirmed.json?.recoveryCodes ?? []) redactor.add(code);

      t.allow('console', /Failed to load resource.*(401|403|429)/i, 'a wrong code is answered with HTTP 401 and the browser logs it');
      const session = await t.open({ token: null });
      const { page } = session;
      await page.goto(session.url('/'), { waitUntil: 'domcontentloaded' });
      await settle(page);
      await signInForm(page, name, password);
      const codeField = page.getByLabel(FORM.codeField);
      await codeField.waitFor({ state: 'visible', timeout: 15_000 }).catch(() => {});
      t.must('the sign-in asks for the MFA code after the password', await codeField.isVisible(), 'no code field');
      t.check('the password form is no longer shown', (await page.getByLabel(FORM.passwordField).count()) === 0, 'the password field is still there');
      await codeField.fill('000000');
      await page.keyboard.press('Enter');
      const alert = page.locator('.ant-alert-error').first();
      await alert.waitFor({ state: 'visible', timeout: 15_000 }).catch(() => {});
      t.check('a wrong code shows an error and keeps the code step', (await alert.isVisible()) && await codeField.isVisible(), 'no error or the step closed');
      t.check('a wrong code does not sign in', (await accountMenu(page).count()) === 0, 'signed in with a wrong code');

      await codeField.fill(await freshCode(secret));
      await page.keyboard.press('Enter');
      await accountMenu(page).waitFor({ state: 'visible', timeout: 20_000 }).catch(() => {});
      t.check('the right code signs in', await accountMenu(page).isVisible(), 'still on the code step');
      t.check('the account menu names the user', ((await accountMenu(page).getAttribute('aria-label').catch(() => '')) ?? '').includes(name), 'another user');
    }
  }
];
