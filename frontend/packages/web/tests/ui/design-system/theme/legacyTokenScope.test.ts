import { readFileSync } from 'node:fs';
import path from 'node:path';
import { describe, expect, test } from 'vitest';
import { readAppStyles } from '../../../appStyles.mjs';

/**
 * The legacy colour variables (`--ink-*`, `--brand-*`, `--white`, `--line`, status colours) are
 * aliases of the antd variables, and a custom property that reads `var(--ant-...)` is resolved on
 * the element that declares it. antd renders modals, drawers, dropdowns, popovers, tooltips and
 * pickers in portals outside the app root, so every portal root must declare the aliases itself;
 * otherwise the value inherited from `:root` is the light fallback and a dark theme paints light
 * colours inside those surfaces.
 */
const css = readAppStyles('src').replace(/\r\n/g, '\n');
const stripped = css.replace(/\/\*[\s\S]*?\*\//g, '');

const portalRoots = [
  '.ant-modal-root',
  '.ant-drawer-root',
  '.ant-drawer',
  '.ant-dropdown',
  '.ant-select-dropdown',
  '.ant-picker-dropdown',
  '.ant-popover',
  '.ant-tooltip',
  '.ant-message',
  '.ant-notification',
];

/** The individual selectors of a rule's selector list (an exact match, not a substring match). */
const tokens = (selectors: string) => selectors.split(/[,\s():]+/).filter(Boolean);

const aliasBlock = (() => {
  const start = stripped.indexOf(':root,');
  const open = stripped.indexOf('{', start);
  return { selectors: stripped.slice(start, open), body: stripped.slice(open + 1, stripped.indexOf('\n}\n', open)) };
})();

describe('legacy colour variables on portal roots', () => {
  test('the alias block is declared on the app root and on every portal root', () => {
    for (const root of ['.ant-app', ...portalRoots]) {
      expect(tokens(aliasBlock.selectors), `${root} must redeclare the legacy variables`).toContain(root);
    }
  });

  test('the dark overrides are declared on the same portal roots', () => {
    const dark = stripped.slice(stripped.indexOf('.ant-app.lari-theme--dark,'));
    const selectors = dark.slice(0, dark.indexOf('{'));
    for (const root of portalRoots) {
      expect(tokens(selectors), `${root} must receive the dark overrides`).toContain(root);
    }
    expect(selectors).toContain("html[data-lari-theme='dark']");
  });

  test('every ink and brand variable is an antd token alias, with a fallback only', () => {
    const declarations = [...aliasBlock.body.matchAll(/--(ink|brand)-(\d+):\s*([^;]+);/g)];
    expect(declarations.length).toBeGreaterThanOrEqual(15);
    for (const [, family, step, value] of declarations) {
      expect(value, `--${family}-${step}`).toMatch(/^var\(--ant-[a-z-]+,/);
    }
  });
});
