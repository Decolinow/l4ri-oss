import { describe, expect, test } from 'vitest';
import { declarations } from './cssRules';

/**
 * At 390px the header must keep the title, the connection dot and the header buttons on one line: the title
 * block shrinks (min-width: 0, with an ellipsis) and the button group keeps its size. The agent choice now
 * lives next to the message box and must be able to shrink there as well.
 */
describe('chat header layout on narrow screens', () => {
  test.each([
    '.chat-header__left',
    '.chat-header__heading',
    '.chat-agent-picker',
  ])('%s can shrink below its content width', (selector) => {
    expect(declarations(selector)['min-width'], selector).toBe('0');
  });

  test('the title block shrinks before it reaches the buttons, and the agent choice never grows', () => {
    expect(declarations('.chat-header__left').flex).toMatch(/^1 1/);
    expect(declarations('.chat-header__heading').flex).toMatch(/^1 1/);
    // Shrink only: growing would widen the picker to its cap on desktop.
    expect(declarations('.chat-agent-picker--composer').flex).toBe('0 1 auto');
  });

  test('the connection indicator keeps its size next to the title', () => {
    expect(declarations('.connection-indicator').flex).toBe('0 0 auto');
  });

  test('the header buttons keep their size and a gap separates them from the title block', () => {
    expect(declarations('.header-badges').flex).toBe('0 0 auto');
    expect(declarations('.chat-header').gap).toBeDefined();
  });

  test('the old header chips are gone', () => {
    expect(declarations('.chat-header__status')).toEqual({});
    expect(declarations('.header-badge')).toEqual({});
  });
});
