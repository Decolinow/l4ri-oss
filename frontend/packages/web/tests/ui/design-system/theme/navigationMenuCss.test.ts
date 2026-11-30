import { describe, expect, test } from 'vitest';
import { declarations } from './cssRules';

/**
 * Guards of the navigation sidebar styling that a refactor could lose without any other test
 * noticing: a visible keyboard ring in the primary text colour, a scrollable menu between a fixed
 * header and a fixed footer, and no hard-coded colours in the menu rules.
 */
describe('navigation menu styling', () => {
  test('the keyboard focus ring uses the primary text colour on the menu root and on its entries', () => {
    const root = declarations('.lari-nav-menu.ant-menu.ant-menu-light.ant-menu-root:focus-visible');
    const entry = declarations('.lari-nav-menu.ant-menu.ant-menu-light .ant-menu-item:not(.ant-menu-item-disabled):focus-visible');
    for (const rule of [root, entry]) {
      expect(rule.outline).toContain('2px solid');
      expect(rule.outline).toContain('--ant-color-primary-text');
    }
  });

  test('only the menu scrolls: the nav fills the space between the brand and the footer', () => {
    const nav = declarations('.frontend-navigation-sidebar__nav');
    expect(nav['overflow-y']).toBe('auto');
    expect(nav['min-height']).toBe('0');
    expect(nav.flex).toBe('1 1 auto');
    expect(declarations('.frontend-app-shell__sidebar').overflow).toBe('hidden');
    expect(declarations('.frontend-navigation-sidebar').height).toBe('100%');
  });

  test('the menu rules take colours from tokens, not literals', () => {
    for (const selector of [
      '.lari-nav-menu.ant-menu',
      '.lari-nav-menu .ant-menu-sub.ant-menu-inline',
      '.frontend-navigation-sidebar__home.ant-btn',
      '.frontend-navigation-sidebar__footer',
      '.lari-tenant-switcher--readonly',
    ]) {
      const values = Object.values(declarations(selector)).join(' ');
      expect(values, selector).not.toMatch(/#[0-9a-f]{3,8}\b/i);
    }
  });
});
