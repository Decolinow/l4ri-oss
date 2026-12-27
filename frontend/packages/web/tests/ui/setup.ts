import { setDefaultLanguage as setSourceLanguage } from '../../src/app/preferences/userPreferences';
import { setDefaultLanguage as setBuiltLanguage } from '../../dist/app/preferences/userPreferences.js';
import { cleanup, configure } from '@testing-library/react';
import { Modal } from 'antd';
import '@testing-library/jest-dom/vitest';
import { afterEach, vi } from 'vitest';
import { loadMarkdownRenderer } from '../../dist/utils/markdownLoader.js';
import { ensureLanguage as downloadSourceTexts } from '../../src/i18n';
import { ensureLanguage as downloadBuiltTexts } from '../../dist/i18n/index.js';
import { pruneStylesForJsdom } from './pruneStylesForJsdom';

// Node 25+ ships its own global `localStorage`. Without --localstorage-file it is an accessor that returns undefined, and
// it shadows the jsdom Storage that Vitest would otherwise copy onto the global object. Put jsdom's Storage back, so the
// tests see the same localStorage on every Node version. On older Node the property already works and is left alone.
if (typeof window.localStorage === 'undefined') {
  const jsdomWindow = (globalThis as unknown as { jsdom?: { window: Window } }).jsdom?.window;
  if (jsdomWindow?.localStorage) {
    Object.defineProperty(globalThis, 'localStorage', {
      configurable: true,
      enumerable: true,
      get: () => jsdomWindow.localStorage,
    });
  }
}
// The markdown parser loads on first use in the application. A test that renders a message expects the formatted text at
// once, so it is loaded before the tests run; tests/ui/utils/lazyHeavyImports.test.tsx covers the first-use path.
await loadMarkdownRenderer();
// The catalogs are downloaded on demand; the translation tests read them at once.
await Promise.all([downloadSourceTexts('pt-BR'), downloadBuiltTexts('pt-BR')]);

// findBy and waitFor poll for up to this long. The default of one second is shorter than the render of an antd modal
// on a machine that is busy with something else (a first run that pulls container images, a loaded CI worker).
configure({ asyncUtilTimeout: 15000 });

Object.defineProperty(window, 'matchMedia', {
  writable: true,
  value: vi.fn().mockImplementation((query: string) => ({
    matches: false,
    media: query,
    onchange: null,
    addListener: vi.fn(),
    removeListener: vi.fn(),
    addEventListener: vi.fn(),
    removeEventListener: vi.fn(),
    dispatchEvent: vi.fn(),
  })),
});

const getComputedStyle = window.getComputedStyle.bind(window);
Object.defineProperty(window, 'getComputedStyle', {
  value: (element: Element) => {
    pruneStylesForJsdom(element.ownerDocument);
    return getComputedStyle(element);
  },
});

class TestResizeObserver implements ResizeObserver {
  observe = vi.fn();
  unobserve = vi.fn();
  disconnect = vi.fn();

  constructor(_callback: ResizeObserverCallback) {}
}

Object.defineProperty(window, 'ResizeObserver', {
  writable: true,
  value: TestResizeObserver,
});

afterEach(async () => {
  Modal.destroyAll();
  cleanup();
  await new Promise<void>((resolve) => setTimeout(resolve, 0));
});

// The screen tests read the English texts; the translation tests set the language they check.
// Tests import either the sources or the built package, each with its own copy of the store.
setSourceLanguage('en-US');
setBuiltLanguage('en-US');
