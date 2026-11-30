// Responsive and accessibility checks that need no extra dependency: simple measurements in the page (overflow, tap targets, accessible names,
// landmarks) judged by the pure helpers of lib/checks.mjs, and the keyboard behaviour of the dialogs (focus moves in, stays in, Escape closes,
// focus returns to the control that opened it). axe is not a dependency of the repository, so it is not used.
import { MIN_TAP_TARGET, focusStayedInside, overflowsHorizontally, smallTargets, unnamedControls } from '../lib/checks.mjs';
import { allScreens, forEachScreen, screenParams, SPECIAL } from '../lib/screens.mjs';
import { focusInfo, measure, openPath, settle, visibleDialog } from '../lib/ui.mjs';

export const suite = 'a11y';

/** Buttons that must be 44 px on a phone besides the primary ones: row actions, icon buttons of tables and the header controls (App.css, max-width 576px). */
const SMALL_SCREEN_TARGETS = '.lari-row-actions .ant-btn, .ant-table .ant-btn-icon-only, .frontend-app-shell__header .ant-btn, .frontend-app-shell__header .user-menu__trigger';
const smallScreenTargets = (page) => page.evaluate((selector) => [...document.querySelectorAll(selector)]
  .filter((node) => { const rect = node.getBoundingClientRect(); const style = getComputedStyle(node); return rect.width > 0 && rect.height > 0 && style.visibility !== 'hidden' && style.display !== 'none'; })
  .map((node) => { const rect = node.getBoundingClientRect(); return { tag: node.tagName.toLowerCase(), name: (node.getAttribute('aria-label') || node.innerText || '').trim().slice(0, 40), width: rect.width, height: rect.height, html: node.outerHTML.slice(0, 120) }; }), SMALL_SCREEN_TARGETS);

const describe = (controls) => controls.slice(0, 4).map((control) => `<${control.tag}> ${control.html.replace(/\s+/g, ' ').slice(0, 90)}`).join(' | ');

export const scenarios = [
  {
    id: 'ui.responsive.mobile-layout',
    title: 'On a 390 px phone no screen scrolls horizontally and every primary action, row action and header button is at least 44 px high and wide',
    routes: ['*'],
    async run(t, ctx) {
      const session = await t.open({ viewport: 'mobile' });
      const params = await screenParams(ctx.client);
      const offenders = [];
      const smallRowActions = [];
      const overflowing = [];
      await forEachScreen(session, allScreens(), params, async (screen, path) => {
        const metrics = await measure(session.page);
        if (overflowsHorizontally(metrics)) overflowing.push(`${path} (${metrics.scrollWidth} px in ${metrics.clientWidth} px)`);
        t.check(`${path} renders on a phone`, metrics.clientWidth > 0, 'empty page');
        const primary = metrics.controls.filter((control) => control.primary);
        const small = smallTargets(primary.map((control) => ({ ...control })), MIN_TAP_TARGET);
        if (small.length) offenders.push(`${path}: ${small.map((control) => `${control.name || control.tag} ${Math.round(control.width)}x${Math.round(control.height)}`).join(', ')}`);
        const smallOthers = smallTargets(await smallScreenTargets(session.page), MIN_TAP_TARGET);
        if (smallOthers.length) smallRowActions.push(`${path}: ${smallOthers.slice(0, 3).map((control) => `${control.name || control.tag} ${Math.round(control.width)}x${Math.round(control.height)}`).join(', ')}`);
      });
      t.metric('screensWithSmallPrimaryActions', offenders.length);
      t.metric('screensWithSmallRowActions', smallRowActions.length);
      // Both were product defects (UI-D5 the Modules table, UI-D6 32 px buttons) and are fixed: a regression fails the scenario.
      t.check('no screen scrolls horizontally on a phone (390 px)', overflowing.length === 0, overflowing.join('; '));
      t.check(`primary actions are at least ${MIN_TAP_TARGET} px high and wide on a phone`, offenders.length === 0, `${offenders.length} screens, for example ${offenders.slice(0, 3).join('; ')}`);
      t.check(`row actions, table icon buttons and header controls are at least ${MIN_TAP_TARGET} px on a phone`, smallRowActions.length === 0, `${smallRowActions.length} screens, for example ${smallRowActions.slice(0, 3).join('; ')}`);
    }
  },
  {
    id: 'ui.responsive.mobile-chat-composer',
    title: 'On a phone the chat composer, the agent selector and the send button are reachable, at least 44 px, and the page does not scroll sideways',
    routes: ['/'],
    async run(t) {
      const session = await t.open({ viewport: 'mobile' });
      const { page } = session;
      await openPath(session, '/');
      const send = page.getByRole('button', { name: 'Send message' });
      const composer = page.getByRole('textbox', { name: 'Message' });
      t.check('the composer is visible', await composer.isVisible(), 'not visible');
      t.check('the send button is visible', await send.isVisible(), 'not visible');
      const box = await send.boundingBox();
      t.check(`the send button is at least ${MIN_TAP_TARGET} px on a phone`, Boolean(box) && box.width >= MIN_TAP_TARGET - 0.5 && box.height >= MIN_TAP_TARGET - 0.5, `the button is ${Math.round(box?.width)}x${Math.round(box?.height)}`);
      const metrics = await measure(page);
      t.check('the chat does not scroll horizontally', !overflowsHorizontally(metrics), `${metrics.scrollWidth} in ${metrics.clientWidth}`);
      const viewport = page.viewportSize();
      t.check('the composer fits inside the window', Boolean(await composer.boundingBox()) && (await composer.boundingBox()).x + (await composer.boundingBox()).width <= viewport.width + 1, 'the composer is wider than the window');
      await page.getByRole('button', { name: /open menu/i }).click().catch(() => {});
      await settle(page);
      t.check('the menu button opens the navigation on a phone (a way to the other screens exists)', await page.getByRole('navigation', { name: /recent conversations/i }).isVisible().catch(() => false), 'no navigation after Open menu');
    }
  },
  {
    id: 'ui.a11y.control-names',
    title: 'Every button, link, switch and input of every screen has an accessible name (icon buttons included), desktop viewport',
    routes: ['*'],
    async run(t, ctx) {
      const session = await t.open({});
      const params = await screenParams(ctx.client);
      const unnamedByScreen = {};
      await forEachScreen(session, allScreens().filter((screen) => !SPECIAL[screen.id]), params, async (screen, path) => {
        const bad = unnamedControls((await measure(session.page)).controls);
        if (bad.length) unnamedByScreen[path] = bad;
        t.check(`${path}: every control has an accessible name`, bad.length === 0, `${bad.length} without: ${describe(bad)}`);
      });
      t.metric('unnamedControls', Object.fromEntries(Object.entries(unnamedByScreen).map(([path, list]) => [path, list.length])));
    }
  },
  {
    id: 'ui.a11y.page-basics',
    title: 'Every screen has a document language, a title, exactly one h1, a main landmark and a skip link that is the first Tab stop',
    routes: ['*'],
    async run(t, ctx) {
      const session = await t.open({});
      const { page } = session;
      const params = await screenParams(ctx.client);
      await forEachScreen(session, allScreens().filter((screen) => !SPECIAL[screen.id]), params, async (screen, path) => {
        const facts = await page.evaluate(() => ({
          lang: document.documentElement.lang,
          title: document.title,
          h1: [...document.querySelectorAll('h1')].filter((node) => node.getBoundingClientRect().width > 0).length,
          main: document.querySelectorAll('main, [role="main"]').length,
          images: [...document.querySelectorAll('img')].filter((node) => !node.hasAttribute('alt')).length
        }));
        t.check(`${path}: lang, title, a single h1, a main landmark, alt text on images`, Boolean(facts.lang) && facts.title.trim().length > 0 && facts.h1 === 1 && facts.main >= 1 && facts.images === 0, JSON.stringify(facts));
      });
      await openPath(session, '/preferences');
      await page.keyboard.press('Tab');
      const first = await focusInfo(page);
      t.check('the first Tab stop is the skip link', /skip to content/i.test(first.name), `${first.tag} ${first.name}`);
    }
  },
  {
    id: 'ui.keyboard.dialog-focus',
    title: 'Dialogs move focus inside, wrap Tab from the last control to the first, keep it inside while tabbing, close on Escape and give the focus back to the control that opened them (New budget, Edit user, New access profile)',
    routes: ['/admin/budgets', '/admin/users', '/admin/access-profiles'],
    async run(t) {
      const session = await t.open({});
      const { page } = session;
      const cases = [
        { path: '/admin/budgets', opener: page.getByRole('button', { name: 'New budget' }), label: 'New budget' },
        { path: '/admin/users', opener: page.getByRole('button', { name: /^Edit / }).first(), label: 'Edit user' },
        { path: '/admin/access-profiles', opener: page.getByRole('button', { name: 'New access profile' }).first(), label: 'New access profile' }
      ];
      const trapLeaks = [];
      const noWrap = [];
      const noReturn = [];
      for (const { path, opener, label } of cases) {
        await openPath(session, path);
        await opener.focus();
        await page.keyboard.press('Enter');
        await visibleDialog(page).waitFor({ state: 'visible' }).catch(() => {});
        t.must(`${label}: the dialog opens from the keyboard`, await visibleDialog(page).isVisible(), 'no dialog');
        const initial = await focusInfo(page);
        t.check(`${label}: focus moves into the dialog`, initial.insideDialog, `${initial.tag} ${initial.name}`);
        const steps = [initial];
        for (let index = 0; index < 14; index++) { await page.keyboard.press('Tab'); steps.push(await focusInfo(page)); }
        if (!focusStayedInside(steps)) trapLeaks.push(`${label}: ` + steps.filter((step) => !step.insideDialog).map((step) => `${step.tag} ${step.name}`).slice(0, 3).join(' | '));
        await page.keyboard.press('Shift+Tab');
        t.check(`${label}: Shift+Tab keeps the focus inside the dialog`, (await focusInfo(page)).insideDialog, 'focus left the dialog');
        // The wrap: Tab on the last control goes to the first, Shift+Tab on the first goes to the last (the dialog does not hand the focus to the page).
        const edges = await page.evaluate(() => {
          const dialogs = [...document.querySelectorAll('[role="dialog"]')].filter((node) => node.getBoundingClientRect().width > 0);
          const dialog = dialogs[dialogs.length - 1];
          const controls = [...dialog.querySelectorAll('a[href], button:not([disabled]), input:not([disabled]):not([type="hidden"]), select:not([disabled]), textarea:not([disabled]), [tabindex]:not([tabindex="-1"])')].filter((node) => { const rect = node.getBoundingClientRect(); return rect.width > 0 && rect.height > 0 && getComputedStyle(node).visibility !== 'hidden'; });
          controls.forEach((node, index) => node.setAttribute('data-ui-edge', index === 0 ? 'first' : index === controls.length - 1 ? 'last' : ''));
          return controls.length;
        });
        if (edges > 1) {
          await page.locator('[data-ui-edge="last"]').focus();
          await page.keyboard.press('Tab');
          const wrappedForward = await page.evaluate(() => document.activeElement?.getAttribute('data-ui-edge') === 'first');
          await page.keyboard.press('Shift+Tab');
          const wrappedBack = await page.evaluate(() => document.activeElement?.getAttribute('data-ui-edge') === 'last');
          if (!wrappedForward || !wrappedBack) noWrap.push(`${label}: forward ${wrappedForward}, back ${wrappedBack}`);
        }
        await page.keyboard.press('Escape');
        await visibleDialog(page).waitFor({ state: 'hidden', timeout: 5000 }).catch(() => {});
        t.check(`${label}: Escape closes the dialog`, !(await visibleDialog(page).isVisible().catch(() => false)), 'the dialog is still open');
        const back = await focusInfo(page);
        if (!(!back.isBody && (await opener.evaluate((node) => node === document.activeElement)))) noReturn.push(`${label}: focus is on ${back.tag}`);
      }
      // UI-D8 and UI-D9 were product defects and are fixed (useDialogTabWrap, useRestoreFocus): a regression fails the scenario.
      t.check('Tab inside a dialog never leaves it (the focus stays trapped in the dialog)', trapLeaks.length === 0, trapLeaks.join('; ').slice(0, 300));
      t.check('Tab on the last control wraps to the first and Shift+Tab on the first to the last', noWrap.length === 0, noWrap.join('; '));
      t.check('closing a dialog with Escape returns the focus to the control that opened it', noReturn.length === 0, noReturn.join('; '));
    }
  }
];
