import React from 'react';
import { render, screen } from '@testing-library/react';
import { expect, test, vi } from 'vitest';
import { FrontendModuleBoundary } from '../../../../dist/app/frontend/FrontendModuleBoundary.js';

test('contains a module render failure and presents a reload fallback', () => {
  const errorSpy = vi.spyOn(console, 'error').mockImplementation(() => undefined);

  function BrokenModule(): React.JSX.Element {
    throw new Error('module failed');
  }

  render(
    <FrontendModuleBoundary moduleId="insights">
      <BrokenModule />
    </FrontendModuleBoundary>
  );

  expect(screen.getByRole('alert')).toHaveTextContent('insights module could not be loaded');
  expect(screen.getByRole('button', { name: 'Reload module' })).toBeInTheDocument();
  errorSpy.mockRestore();
});
