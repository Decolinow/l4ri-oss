// Page helpers: waiting for the console to settle, finding dialogs, selects and messages, and the in-page measurements (overflow, tap targets,
// unnamed controls) whose verdicts live in checks.mjs. The console is built with Ant Design: its class names are used only where there is
// no role or label to find an element by.

/** The console is idle when no spinner or skeleton is showing; a short pause lets the last render land. */
export async function settle(page, { timeout = 8000, pause = 250 } = {}) {
  await page.waitForLoadState('domcontentloaded').catch(() => {});
  await page.waitForFunction(() => {
    const busy = [...document.querySelectorAll('.ant-spin-spinning, .ant-skeleton-active, [aria-busy="true"]')].some((element) => {
      const rect = element.getBoundingClientRect();
      return rect.width > 0 && rect.height > 0;
    });
    return !busy;
  }, null, { timeout }).catch(() => {});
  await page.waitForTimeout(pause);
}

/** Opens a path of the console and waits for it to settle; reports whether the sign-in form was shown instead. */
export async function openPath(session, path) {
  await session.page.goto(session.url(path), { waitUntil: 'domcontentloaded' });
  await settle(session.page);
  return { signedOut: await session.page.getByRole('button', { name: /sign in to lari/i }).isVisible().catch(() => false) };
}

export const visibleDialog = (page) => page.locator('[role="dialog"]:visible').last();

/** Texts of the error messages the console shows inline: alerts, toasts, field errors. */
export async function inlineErrors(page) {
  return page.evaluate(() => {
    const selectors = ['.ant-alert-error', '.ant-message-error', '.ant-notification-notice-error', '.ant-form-item-explain-error', '[role="alert"].error'];
    const seen = new Set();
    for (const element of document.querySelectorAll(selectors.join(','))) {
      const rect = element.getBoundingClientRect();
      if (rect.width === 0 || rect.height === 0) continue;
      const text = (element.innerText || '').trim().replace(/\s+/g, ' ');
      if (text) seen.add(text.slice(0, 200));
    }
    return [...seen];
  });
}

/** Texts of the success or info toasts (a saved confirmation). */
export async function toasts(page) {
  return page.evaluate(() => [...document.querySelectorAll('.ant-message-notice, .ant-notification-notice')].map((element) => (element.innerText || '').trim().replace(/\s+/g, ' ')).filter(Boolean));
}

/** Chooses an option of an Ant Design select (or combobox) by its visible text. */
export async function chooseOption(page, combobox, optionText) {
  await combobox.click();
  const option = page.locator('.ant-select-dropdown:visible [role="option"], .ant-select-dropdown:visible .ant-select-item-option').filter({ hasText: optionText }).first();
  await option.waitFor({ state: 'visible' });
  await option.click();
}

/** A table row (or list row) that contains the text. */
export const rowWith = (page, text) => page.locator('tr, [role="row"], li').filter({ hasText: text }).first();

/** Measures the page in the browser: horizontal overflow, the size of the buttons and links, the controls without an accessible name. */
export async function measure(page) {
  return page.evaluate(() => {
    const visible = (element) => {
      const rect = element.getBoundingClientRect();
      const style = getComputedStyle(element);
      return rect.width > 0 && rect.height > 0 && style.visibility !== 'hidden' && style.display !== 'none';
    };
    const nameOf = (element) => {
      const labelledBy = element.getAttribute('aria-labelledby');
      const labelled = labelledBy ? labelledBy.split(/\s+/).map((id) => document.getElementById(id)?.innerText ?? '').join(' ') : '';
      return (element.getAttribute('aria-label') || labelled || element.innerText || element.getAttribute('title') || element.getAttribute('alt') || element.querySelector('img[alt]')?.getAttribute('alt') || element.querySelector('[aria-label]')?.getAttribute('aria-label') || element.getAttribute('placeholder') || element.value || '').trim().replace(/\s+/g, ' ');
    };
    const controls = [...document.querySelectorAll('button, a[href], [role="button"], [role="tab"], [role="switch"], [role="checkbox"], input:not([type="hidden"]), select, textarea')].filter(visible);
    return {
      scrollWidth: document.documentElement.scrollWidth,
      clientWidth: document.documentElement.clientWidth,
      controls: controls.map((element) => {
        const rect = element.getBoundingClientRect();
        let name = nameOf(element);
        if (!name && element.id) name = document.querySelector(`label[for="${CSS.escape(element.id)}"]`)?.innerText?.trim() ?? '';
        if (!name && element.closest('label')) name = element.closest('label').innerText.trim();
        return { primary: element.matches('.ant-btn-primary, .button--primary, [aria-label="Send message"]'), tag: element.tagName.toLowerCase(), role: element.getAttribute('role') ?? '', name: name.slice(0, 60), width: rect.width, height: rect.height, html: element.outerHTML.slice(0, 120) };
      })
    };
  });
}

/** The element that has the keyboard focus: tag, accessible name and whether it is inside the topmost dialog. */
export async function focusInfo(page) {
  return page.evaluate(() => {
    const active = document.activeElement;
    const dialogs = [...document.querySelectorAll('[role="dialog"]')].filter((element) => element.getBoundingClientRect().width > 0);
    const dialog = dialogs[dialogs.length - 1] ?? null;
    return {
      tag: active?.tagName?.toLowerCase() ?? '',
      name: (active?.getAttribute('aria-label') || active?.innerText || active?.getAttribute('placeholder') || '').trim().replace(/\s+/g, ' ').slice(0, 60),
      insideDialog: Boolean(dialog && active && dialog.contains(active)),
      isBody: active === document.body
    };
  });
}

/**
 * Confirms the confirmation the console shows before a destructive action (a modal or a popover with a red primary button such as "Delete memory").
 * Waits briefly for it; returns the label of the button it pressed, or null when no confirmation was asked.
 */
export async function confirmDestructive(page, { wait = 3000 } = {}) {
  const box = page.locator('.ant-modal-confirm:visible, .ant-popconfirm:visible, .ant-modal-wrap:visible [role="dialog"]:visible').last();
  try {
    await box.waitFor({ state: 'visible', timeout: wait });
  } catch {
    return null;
  }
  const button = box.locator('button.ant-btn-dangerous, button.ant-btn-primary').last();
  const label = ((await button.innerText()) || '').trim();
  await button.click();
  return label;
}
