import { defineConfig } from 'vitest/config';

export default defineConfig({
  esbuild: {
    jsx: 'automatic',
    jsxImportSource: 'react',
  },
  test: {
    include: ['tests/ui/**/*.test.ts', 'tests/ui/**/*.test.tsx'],
    environment: 'jsdom',
    setupFiles: ['./tests/ui/setup.ts'],
    restoreMocks: true,
    maxWorkers: 4,
    testTimeout: 30000,
  },
});
