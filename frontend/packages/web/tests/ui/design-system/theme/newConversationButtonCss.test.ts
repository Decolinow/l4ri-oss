import { describe, expect, test } from 'vitest';
import { declarations } from './cssRules';

/** The new-conversation button and the composer settings control: states and sizes the stylesheet must keep. */
describe('new conversation button', () => {
  test('uses theme tokens only, with no literal brand colour or gradient', () => {
    for (const selector of ['.new-chat-button', '.new-chat-button__icon', '.new-chat-button--compact']) {
      const rule = JSON.stringify(declarations(selector));
      expect(rule, selector).not.toMatch(/#[0-9a-f]{3,8}\b/i);
      expect(rule, selector).not.toMatch(/gradient/);
    }
  });

  test('has hover, press, focus and aria-disabled states', () => {
    expect(declarations(".new-chat-button:hover:not([aria-disabled='true'])")['border-color']).toBeDefined();
    expect(declarations(".new-chat-button:active:not([aria-disabled='true'])").transform).toMatch(/scale/);
    expect(declarations('.new-chat-button:focus-visible').outline).toMatch(/^2px solid var\(--ant-color-primary\)/);
    expect(declarations(".new-chat-button[aria-disabled='true']").cursor).toBe('not-allowed');
  });

  test('the label truncates instead of overflowing a narrow sidebar', () => {
    const label = declarations('.new-chat-button__label');
    expect(label['min-width']).toBe('0');
    expect(label['text-overflow']).toBe('ellipsis');
  });

  test('the compact button and the composer controls are touch targets on a phone', () => {
    const phone = declarations('.new-chat-button--compact', '(max-width: 576px)');
    expect(phone.width).toBe('var(--lari-touch-target)');
    expect(declarations('.composer-settings-button', '(max-width: 576px)').height).toBe('var(--lari-touch-target)');
    expect(declarations('.attach-button', '(max-width: 576px)').width).toBe('var(--lari-touch-target)');
  });
});

describe('composer toolbar', () => {
  test('the action row shrinks and the hint truncates before the send button is pushed out', () => {
    expect(declarations('.composer__actions')['min-width']).toBe('0');
    expect(declarations('.composer__hint')['text-overflow']).toBe('ellipsis');
  });
});

describe('conversation list', () => {
  test('rows keep their icon and let the row actions float over the end of the row', () => {
    expect(declarations('.session-item__main > svg').flex).toBe('0 0 auto');
    expect(declarations('.session-item__delete').position).toBe('absolute');
    expect(declarations('.session-item__rename').position).toBe('absolute');
  });

  test('the welcome cards title is a label-size step above its description', () => {
    expect(declarations('.suggestion-card strong')['font-size']).toBe('var(--font-size-label)');
  });
});
