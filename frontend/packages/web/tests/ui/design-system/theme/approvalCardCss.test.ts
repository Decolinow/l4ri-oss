import { describe, expect, test } from 'vitest';
import { declarations } from './cssRules';

/**
 * The paused-approval card must fit a 375 px screen and its decisions must be touch targets. The first rule is the one the
 * host console carried in its own stylesheet: a grid track grows to its widest line unless it is
 * `minmax(0, 1fr)`, and a tool card with a long prompt then pushed the Approve button off the screen.
 */
describe('approval card layout', () => {
  test.each(['.action-group__details', '.tool-card__details'])('%s is one column that may shrink', (selector) => {
    expect(declarations(selector)['grid-template-columns'], selector).toBe('minmax(0, 1fr)');
  });

  test('Deny and Approve are 44 px high at every width', () => {
    expect(declarations('.approval__actions .button')['min-height']).toMatch(/var\(--lari-touch-target, 44px\)/);
  });

  test('the sentence wraps instead of widening the card, and the labelled rows shrink', () => {
    expect(declarations('.approval__sentence')['overflow-wrap']).toBe('anywhere');
    expect(declarations('.approval__copy')['min-width']).toBe('0');
    expect(declarations('.approval-arguments__row')['grid-template-columns']).toMatch(/minmax\(0, 1fr\)/);
    expect(declarations('.approval-arguments__row dd')['overflow-wrap']).toBe('anywhere');
  });

  test('on a phone the two buttons share the width and the argument rows stack', () => {
    expect(declarations('.approval__actions', '(max-width: 700px)')['grid-template-columns']).toBe('repeat(auto-fit, minmax(min(88px, 100%), 1fr))');
    expect(declarations('.approval-arguments__row', '(max-width: 700px)')['grid-template-columns']).toBe('minmax(0, 1fr)');
  });
});
