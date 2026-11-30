import React from 'react';
import { act, cleanup, render } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, test } from 'vitest';
import { LariThemeProvider, useLariTheme } from '../../../../dist/design-system/theme/LariThemeProvider.js';

function ModeControls() {
  const { mode, setMode } = useLariTheme();
  return (
    <>
      <span data-testid="mode">{mode}</span>
      <button type="button" onClick={() => setMode(mode === 'dark' ? 'light' : 'dark')}>toggle</button>
    </>
  );
}

beforeEach(() => {
  window.localStorage.clear();
  document.documentElement.removeAttribute('style');
  document.documentElement.removeAttribute('data-lari-theme');
  document.body.removeAttribute('style');
});

afterEach(() => {
  cleanup();
});

describe('LariThemeProvider page base', () => {
  test('paints the body with the dark layout background and text colour', () => {
    window.localStorage.setItem('lari.theme-mode', 'dark');
    render(<LariThemeProvider><ModeControls /></LariThemeProvider>);

    expect(document.body.style.backgroundColor).toBe('rgb(14, 17, 22)'); // colorBgLayout #0e1116
    expect(document.body.style.color).toBe('rgb(232, 235, 240)'); // colorText #e8ebf0
    expect(document.documentElement.style.colorScheme).toBe('dark');
    expect(document.documentElement.dataset.lariTheme).toBe('dark');
  });

  test('paints the body with the light layout background and text colour', () => {
    window.localStorage.setItem('lari.theme-mode', 'light');
    render(<LariThemeProvider><ModeControls /></LariThemeProvider>);

    expect(document.body.style.backgroundColor).toBe('rgb(246, 247, 251)'); // #f6f7fb
    expect(document.body.style.color).toBe('rgb(23, 28, 51)'); // #171c33
    expect(document.documentElement.style.colorScheme).toBe('light');
  });

  test('follows a mode change without a reload', () => {
    window.localStorage.setItem('lari.theme-mode', 'light');
    const { getByText } = render(<LariThemeProvider><ModeControls /></LariThemeProvider>);

    act(() => { getByText('toggle').click(); });

    expect(document.body.style.backgroundColor).toBe('rgb(14, 17, 22)');
    expect(document.documentElement.dataset.lariTheme).toBe('dark');
  });

  test('a first visit stores nothing and follows the system; an explicit choice is stored', () => {
    const { getByText, getByTestId } = render(<LariThemeProvider><ModeControls /></LariThemeProvider>);

    expect(window.localStorage.getItem('lari.theme-mode')).toBeNull();
    expect(['light', 'dark']).toContain(getByTestId('mode').textContent);

    act(() => { getByText('toggle').click(); });

    expect(['light', 'dark']).toContain(window.localStorage.getItem('lari.theme-mode'));
  });

  test('the system preference follows the operating system live', () => {
    let matches = false;
    const listeners = new Set<() => void>();
    const original = window.matchMedia;
    window.matchMedia = ((query: string) => ({
      get matches() { return query.includes('dark') ? matches : false; },
      media: query,
      addEventListener: (_: string, listener: () => void) => listeners.add(listener),
      removeEventListener: (_: string, listener: () => void) => listeners.delete(listener),
    })) as unknown as typeof window.matchMedia;
    try {
      const { getByTestId } = render(<LariThemeProvider><ModeControls /></LariThemeProvider>);
      expect(getByTestId('mode').textContent).toBe('light');

      act(() => { matches = true; listeners.forEach((listener) => listener()); });

      expect(getByTestId('mode').textContent).toBe('dark');
    } finally {
      window.matchMedia = original;
    }
  });

  test('restores what it changed when it unmounts', () => {
    document.body.style.backgroundColor = 'rgb(1, 2, 3)';
    window.localStorage.setItem('lari.theme-mode', 'dark');
    const { unmount } = render(<LariThemeProvider><ModeControls /></LariThemeProvider>);

    unmount();

    expect(document.body.style.backgroundColor).toBe('rgb(1, 2, 3)');
    expect(document.body.style.color).toBe('');
    expect(document.documentElement.style.colorScheme).toBe('');
    expect(document.documentElement.hasAttribute('data-lari-theme')).toBe(false);
  });
});
