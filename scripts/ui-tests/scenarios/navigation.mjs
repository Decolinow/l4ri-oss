// Every screen address of the console (derived from the source, see lib/routes.mjs) opens, shows its heading and logs nothing to the console,
// in the light theme, in the dark theme and on a 390 px phone. A run that logs a console error or answers a 5xx on any of them fails the scenario.
import { forEachScreen, allScreens, screenParams, SPECIAL } from '../lib/screens.mjs';
import { inlineErrors, settle } from '../lib/ui.mjs';

export const suite = 'navigation';

const NOT_FOUND = /page not found|something went wrong|unexpected error/i;

async function visitAll(t, ctx, { viewport, theme }) {
  const session = await t.open({ viewport, theme });
  const { page } = session;
  const params = await screenParams(ctx.client);
  const screens = allScreens();
  t.metric('screens', screens.length);
  const skipped = await forEachScreen(session, screens, params, async (screen, path, state) => {
    const special = SPECIAL[screen.id];
    const heading = (await page.locator('h1:visible').first().innerText().catch(() => '')).trim();
    const body = await page.locator('body').innerText();
    t.check(`${path} stays signed in`, !state.signedOut, 'the sign-in form was shown');
    if (special) {
      t.check(`${path} shows its own message (${special.reason})`, special.text.test(body), body.slice(0, 160));
    } else {
      t.check(`${path} shows a heading`, heading.length > 0 && !NOT_FOUND.test(heading), heading || 'no h1');
    }
    const errors = await inlineErrors(page);
    // Some screens show an error alert as their own state (the callback without a code); the others must show none.
    t.check(`${path} shows no inline error`, special ? true : errors.length === 0, errors.join(' | '));
  });
  for (const screen of skipped) t.skipCheck(`${screen.path} renders`, `no real ${screen.param} is available on this stack`);
  await settle(page);
}

export const scenarios = [
  {
    id: 'ui.nav.routes-light',
    title: 'Every route and screen view opens without console errors or 5xx (desktop, light theme)',
    routes: ['*'],
    run: (t, ctx) => visitAll(t, ctx, { viewport: 'desktop', theme: 'light' })
  },
  {
    id: 'ui.nav.routes-dark',
    title: 'Every route and screen view opens without console errors or 5xx (desktop, dark theme)',
    routes: ['*'],
    run: (t, ctx) => visitAll(t, ctx, { viewport: 'desktop', theme: 'dark' })
  },
  {
    id: 'ui.nav.routes-mobile',
    title: 'Every route and screen view opens without console errors or 5xx (390 px phone viewport)',
    routes: ['*'],
    run: (t, ctx) => visitAll(t, ctx, { viewport: 'mobile', theme: 'light' })
  },
  {
    id: 'ui.nav.not-found',
    title: 'An unknown address shows the Page not found screen with a way back to the chat',
    routes: ['*'],
    async run(t) {
      const session = await t.open({});
      const { page } = session;
      await page.goto(session.url('/no/such/lari-ui-route'), { waitUntil: 'domcontentloaded' });
      await settle(page);
      t.check('the heading says the page was not found', /page not found/i.test(await page.locator('h1:visible').first().innerText()), 'no Page not found heading');
      t.check('the address that was asked for is named', (await page.locator('body').innerText()).includes('/no/such/lari-ui-route'), 'address missing');
      await page.getByRole('button', { name: /back to chat/i }).click();
      await settle(page);
      t.check('Back to chat opens the chat home', new URL(page.url()).pathname === '/' && await page.getByRole('textbox', { name: /message/i }).first().isVisible(), page.url());
    }
  },
  {
    id: 'ui.nav.sidebar-links',
    title: 'Every entry of the navigation menu opens a screen of the console (click through, no reload)',
    routes: ['*'],
    async run(t) {
      const session = await t.open({});
      const { page } = session;
      await page.goto(session.url('/admin/users'), { waitUntil: 'domcontentloaded' });
      await settle(page);
      const entries = await page.locator('nav [role="menuitem"], [role="menu"] [role="menuitem"]').evaluateAll((nodes) => nodes.map((node) => (node.getAttribute('aria-label') || node.innerText || '').trim()).filter(Boolean));
      t.must('the menu lists entries', entries.length >= 8, `${entries.length} entries`);
      t.addEvidence('entries', entries.join(', ').slice(0, 200));
      for (const label of [...new Set(entries)].filter((entry) => !/^(Knowledge & AI|Administration|Platform setup|Governance)$/.test(entry))) {
        const entry = page.locator('[role="menuitem"]').filter({ hasText: label }).first();
        if (!(await entry.isVisible().catch(() => false))) { t.skipCheck(`the entry ${label} opens a screen`, 'the entry is inside a collapsed group'); continue; }
        await entry.click();
        await settle(page);
        const heading = (await page.locator('h1:visible').first().innerText().catch(() => '')).trim();
        t.check(`the entry ${label} opens a screen with a heading`, heading.length > 0 && !NOT_FOUND.test(heading), heading || 'no h1');
      }
    }
  }
];
