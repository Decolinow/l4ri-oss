import { afterEach, expect, test, vi } from 'vitest';
import React from 'react';
import { render, screen } from '@testing-library/react';
import ErrorBoundary from '../../../dist/app/ErrorBoundary.js';

function Boom(): React.ReactElement {
  throw new Error('boom');
}

afterEach(() => {
  vi.restoreAllMocks();
});

test('renders children when there is no error', () => {
  render(
    <ErrorBoundary>
      <div>All good</div>
    </ErrorBoundary>
  );

  expect(screen.getByText('All good')).toBeInTheDocument();
});

test('renders a recoverable fallback instead of unmounting on a render error', () => {
  // React logs the error to the console by default; keep the test output
  // clean without hiding a genuine assertion failure.
  vi.spyOn(console, 'error').mockImplementation(() => {});

  render(
    <ErrorBoundary>
      <Boom />
    </ErrorBoundary>
  );

  expect(screen.getByRole('alert')).toBeInTheDocument();
  expect(screen.getByText(/something went wrong/i)).toBeInTheDocument();
  expect(screen.getByRole('button', { name: /reload/i })).toBeInTheDocument();
});
