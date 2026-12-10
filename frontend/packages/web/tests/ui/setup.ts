import { cleanup, configure } from '@testing-library/react';
import { Modal } from 'antd';
import '@testing-library/jest-dom/vitest';
import { afterEach, vi } from 'vitest';
import { loadMarkdownRenderer } from '../../dist/utils/markdownLoader.js';

// The markdown parser loads on first use in the application. A test that renders a message expects the formatted text at
// once, so it is loaded before the tests run; tests/ui/utils/lazyHeavyImports.test.tsx covers the first-use path.
await loadMarkdownRenderer();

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
  value: (element: Element) => getComputedStyle(element),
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
