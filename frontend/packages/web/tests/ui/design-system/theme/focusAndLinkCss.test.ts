import { describe, expect, test } from 'vitest';
import { declarations } from './cssRules';

/**
 * The native focus ring and the violet text roles must follow the theme tokens: a literal translucent violet is about 1.5:1 on
 * the dark surfaces, and --brand-600 is the primary FILL colour (3.5:1 as text on dark). Text uses --brand-700, the primary
 * text colour (6.3:1 light, 9.6:1 dark).
 */
describe('focus ring and violet text follow the theme tokens', () => {
  test('native buttons and textareas draw the focus ring in the primary text colour (3:1 or more in both themes) at 3 px', () => {
    const rule = declarations('button:focus-visible');
    expect(rule.outline).toMatch(/^3px solid var\(--ant-color-primary-text,/);
    expect(rule.outline).not.toMatch(/rgba/);
    expect(declarations('textarea:focus-visible').outline).toBe(rule.outline);
  });

  test.each([
    '.eyebrow',
    '.message__section-label',
    '.rag-results small',
    '.rag-empty-state',
    '.mcp-tool-card code',
    '.integration-section__heading > div',
    '.tool-test > div',
  ])('%s is violet text from the primary text token, not the fill colour', (selector) => {
    // The dark theme may name its own eyebrow colour; without one it is the primary text token.
    expect(declarations(selector).color, selector).toBe(selector === '.eyebrow' ? 'var(--lari-eyebrow-color, var(--brand-700))' : 'var(--brand-700)');
  });

  test.each(['.lari-dt-title__control', ".lari-dt-chip[aria-pressed='true']"])('%s paints its text with the primary text token: the primary fill is 3.8:1 as text on dark', (selector) => {
    expect(declarations(selector).color, selector).toMatch(/^var\(--ant-color-primary-text,/);
  });
});
