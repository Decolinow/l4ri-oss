import { readFileSync } from 'node:fs';
import path from 'node:path';
import { describe, expect, test } from 'vitest';
import { declarations } from './cssRules';
import { readAppStyles } from '../../../appStyles.mjs';

/**
 * Primary actions are 44 px tap targets on a phone. The rule is one shared block of App.css (global class selectors, so dialogs,
 * drawers and dropdowns are reached) that uses `min-height`, which wins over the generated `height` of antd's size and density
 * variants. jsdom has no layout, so this guards the rule text; the sizes were measured by the real UI suite.
 */
describe('touch targets on a phone', () => {
  const phone = '(max-width: 576px)';
  const primary = '.ant-btn.ant-btn-primary';

  test('the shared tap target token is 44 px', () => {
    expect(declarations(':root')['--lari-touch-target']).toBe('44px');
  });

  test('primary buttons, the legacy primary button and the Send button take the token on both axes', () => {
    for (const selector of [primary, '.button--primary', '.send-button']) {
      const rule = declarations(selector, phone);
      expect(rule['min-height'], selector).toBe('var(--lari-touch-target)');
      expect(rule['min-width'], selector).toBe('var(--lari-touch-target)');
    }
  });

  test('the footer of a form dialog is covered, so Cancel and Save are the same height', () => {
    expect(declarations('.lari-form-footer .ant-btn', phone)['min-height']).toBe('var(--lari-touch-target)');
  });

  test('the rule is not scoped to a screen or to the app root, so portal content (dialogs, drawers, dropdowns) is reached', () => {
    const css = readAppStyles('src');
    expect(css).not.toMatch(/\.lari-app\s+\.ant-btn\.ant-btn-primary/);
    expect(css).not.toMatch(/\.frontend-app-shell__content\s+\.ant-btn\.ant-btn-primary/);
  });

  test('the Send button grows its flex basis with its size', () => {
    expect(declarations('.send-button', phone)['flex-basis']).toBe('var(--lari-touch-target)');
  });
});
