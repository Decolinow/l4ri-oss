import { describe, expect, test } from 'vitest';
import { declarations } from './cssRules';

/**
 * At 390 px nothing widens the page: a wide table scrolls inside its card and the shell lets its children shrink.
 * jsdom has no layout, so this guards the rule text; the overflow was measured in a browser.
 */
describe('horizontal overflow on a phone', () => {
  test('the modules table scrolls inside its own card', () => {
    expect(declarations('.lari-module-table .ant-table-content')['overflow-x']).toBe('auto');
  });

  test('the page shell and the admin page can shrink below their content', () => {
    for (const selector of ['.frontend-app-shell__content', '.admin-page-shell.ant-flex']) {
      const rule = declarations(selector);
      expect(rule['min-width'], selector).toBe('0');
      expect(rule['max-width'], selector).toBe('100%');
    }
  });
});
