import { describe, expect, it } from 'vitest';

// Guards tests/ui/setup.ts: Node 25+ has its own global localStorage that is undefined without --localstorage-file.
describe('test environment storage', () => {
  it.each(['localStorage', 'sessionStorage'] as const)('provides a working window.%s', (name) => {
    const storage = window[name];
    expect(storage).toBeDefined();
    storage.setItem('k', 'v');
    expect(storage.getItem('k')).toBe('v');
    expect(globalThis[name]).toBe(storage);
    storage.clear();
    expect(storage.length).toBe(0);
  });
});
