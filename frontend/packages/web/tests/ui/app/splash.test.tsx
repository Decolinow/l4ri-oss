import { readFileSync } from 'node:fs';
import path from 'node:path';
import { renderHook } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, test, vi } from 'vitest';
import { dismissSplash, useSplashDismissal } from '../../../src/app/splash';

const html = readFileSync(path.resolve(__dirname, '../../../../../apps/oss-web/index.html'), 'utf8');
const script = html.match(/<script id="lari-splash-script">([\s\S]*?)<\/script>/)?.[1] ?? '';
const markup = html.match(/<div id="lari-splash">[\s\S]*?(?=<div id="root">)/)?.[0] ?? '';

function installSplash(stored?: string) {
  document.body.innerHTML = `${markup}<div id="root"></div>`;
  document.documentElement.removeAttribute('data-splash-theme');
  window.localStorage.clear();
  if (stored) window.localStorage.setItem('lari.theme-mode', stored);
  new Function(script)();
}

const splash = () => document.getElementById('lari-splash');

describe('splash handshake', () => {
  beforeEach(() => vi.useFakeTimers());
  afterEach(() => {
    vi.useRealTimers();
    delete window.__lariSplashDone;
    delete (window as unknown as Record<string, unknown>).__lariSplashFail;
    document.body.innerHTML = '';
  });

  test('the page ships the splash markup and the handshake script', () => {
    expect(script).toContain('__lariSplashDone');
    expect(markup).toContain('Loading Lari.AI');
  });

  test('keeps the splash for at least 250 ms, then fades it out and removes it', () => {
    installSplash();
    vi.advanceTimersByTime(100);
    window.__lariSplashDone?.();
    vi.advanceTimersByTime(100);
    expect(splash()).not.toHaveClass('is-done');
    vi.advanceTimersByTime(60);
    expect(splash()).toHaveClass('is-done');
    expect(splash()).not.toBeNull();
    vi.advanceTimersByTime(400);
    expect(splash()).toBeNull();
  });

  test('removes its own styles and theme attribute when it is gone, so the app owns the page afterwards', () => {
    installSplash('dark');
    const style = document.createElement('style');
    style.id = 'lari-splash-css';
    document.head.appendChild(style);
    window.__lariSplashDone?.();
    vi.advanceTimersByTime(1000);
    expect(splash()).toBeNull();
    expect(document.getElementById('lari-splash-css')).toBeNull();
    expect(document.documentElement.hasAttribute('data-splash-theme')).toBe(false);
  });

  test('fades at once when the app was slower than the minimum', () => {
    installSplash();
    vi.advanceTimersByTime(1000);
    window.__lariSplashDone?.();
    vi.advanceTimersByTime(0);
    expect(splash()).toHaveClass('is-done');
  });

  function pendingStylesheet(): HTMLLinkElement {
    const link = document.createElement('link');
    link.rel = 'stylesheet';
    link.media = 'print';
    document.head.appendChild(link);
    return link;
  }

  test('stays up while the non-blocking stylesheet has not arrived, so no unstyled page shows', () => {
    installSplash();
    const link = pendingStylesheet();
    window.__lariSplashDone?.();
    vi.advanceTimersByTime(2000);
    expect(splash()).not.toHaveClass('is-done');
    link.media = 'all';
    vi.advanceTimersByTime(60);
    expect(splash()).toHaveClass('is-done');
    link.remove();
  });

  test('a stylesheet that never arrives does not hold the splash for ever', () => {
    installSplash();
    const link = pendingStylesheet();
    window.__lariSplashDone?.();
    vi.advanceTimersByTime(11000);
    expect(splash()).toBeNull();
    link.remove();
  });

  test('is idempotent and never shows the slow message after the app is done', () => {
    installSplash();
    window.__lariSplashDone?.();
    window.__lariSplashDone?.();
    vi.advanceTimersByTime(20000);
    expect(splash()).toBeNull();
  });

  test('shows the slow message with a Reload button after 15 seconds', () => {
    installSplash();
    vi.advanceTimersByTime(14999);
    expect(splash()).not.toHaveClass('is-slow');
    vi.advanceTimersByTime(2);
    expect(splash()).toHaveClass('is-slow');
    expect(splash()?.textContent).toContain('This is taking longer than expected');
    expect(splash()?.querySelector('.lari-splash__slow button')?.textContent).toBe('Reload');
  });

  test('a failed bundle load shows the error state instead of an endless animation', () => {
    installSplash();
    (window as unknown as { __lariSplashFail: () => void }).__lariSplashFail();
    expect(splash()).toHaveClass('is-failed');
    expect(splash()?.querySelector('.lari-splash__failed')).toHaveAttribute('role', 'alert');
    expect(splash()?.querySelector('.lari-splash__failed button')?.textContent).toBe('Reload');
  });

  test('a module script or preload that fails to load triggers the error state; the optional config does not', () => {
    installSplash();
    const config = document.createElement('script');
    config.src = '/config.js';
    document.head.appendChild(config);
    config.dispatchEvent(new Event('error'));
    expect(splash()).not.toHaveClass('is-failed');
    const bundle = document.createElement('script');
    bundle.type = 'module';
    bundle.src = '/assets/index-abc.js';
    document.head.appendChild(bundle);
    bundle.dispatchEvent(new Event('error'));
    expect(splash()).toHaveClass('is-failed');
    bundle.remove();
    config.remove();
  });

  test('an error after the app finished is ignored', () => {
    installSplash();
    window.__lariSplashDone?.();
    const bundle = document.createElement('script');
    bundle.type = 'module';
    bundle.src = '/assets/late.js';
    document.head.appendChild(bundle);
    bundle.dispatchEvent(new Event('error'));
    expect(splash()).not.toHaveClass('is-failed');
    bundle.remove();
  });

  test.each(['dark', 'light'])('a stored %s theme is applied before the first paint', (mode) => {
    installSplash(mode);
    expect(document.documentElement.getAttribute('data-splash-theme')).toBe(mode);
  });

  test('without a valid stored preference the system colour scheme decides (no attribute)', () => {
    installSplash('sepia');
    expect(document.documentElement.hasAttribute('data-splash-theme')).toBe(false);
  });

  test('the app side calls the handshake once, only when ready, and tolerates a host without a splash', () => {
    const done = vi.fn();
    window.__lariSplashDone = done;
    const { rerender } = renderHook(({ ready }) => useSplashDismissal(ready), { initialProps: { ready: false } });
    expect(done).not.toHaveBeenCalled();
    rerender({ ready: true });
    expect(done).toHaveBeenCalledTimes(1);
    delete window.__lariSplashDone;
    expect(() => dismissSplash()).not.toThrow();
    window.__lariSplashDone = () => { throw new Error('boom'); };
    expect(() => dismissSplash()).not.toThrow();
  });
});
