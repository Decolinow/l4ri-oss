import { describe, expect, test } from 'vitest';
import { declarations } from './cssRules';

const touch = '(pointer: coarse), (max-width: 768px)';

describe('the application shell on a phone', () => {
  test('fixes the window height for the workspace only, never for a page of the core module', () => {
    expect(declarations(".frontend-app-shell[data-layout='workspace']").height).toBe('100dvh');
    expect(declarations(".frontend-app-shell[data-frontend-module='core']")).toEqual({});
  });

  test.each(['.icon-button.menu-button', '.icon-button.sidebar__close', '.ant-modal .ant-modal-close'])('%s is a 44 px target', (selector) => {
    expect(declarations(selector, touch).height).toBe('var(--lari-touch-target, 44px)');
  });

  test('the approval reason is as tall as a touch target', () => {
    expect(declarations('.lari-approval-bar textarea', touch)['min-height']).toBe('var(--lari-touch-target, 44px)');
  });
});
