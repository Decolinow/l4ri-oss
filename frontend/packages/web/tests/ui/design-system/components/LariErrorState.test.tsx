import { expect, test, vi } from 'vitest';
import { fireEvent, render, screen } from '@testing-library/react';
import { LariErrorState as ErrorAlert } from '../../../../dist/design-system/components/LariErrorState.js';
import { ApiRequestError } from '../../../../dist/services/http/api.js';

test('uses the shared alert action for retry', () => {
  const retry = vi.fn();

  render(<ErrorAlert variant="compact" message="Could not load records." retry={retry} />);

  expect(screen.getByRole('alert')).toHaveTextContent('Could not load records.');
  fireEvent.click(screen.getByRole('button', { name: 'Retry' }));
  expect(retry).toHaveBeenCalledTimes(1);
});

const causes = [
  { cause: 'authentication-required', title: 'Sign in to continue', copy: /session may have expired/, retry: false },
  { cause: 'module-disabled', title: 'This module is turned off', copy: /Ask an administrator to enable/, retry: false },
  { cause: 'permission-denied', title: 'You do not have access', copy: /Ask an administrator for access/, retry: false },
  { cause: 'not-found', title: 'Not found', copy: /moved or deleted/, retry: false },
  { cause: 'unavailable', title: 'Service unavailable', copy: /Check that the service is running and try again/, retry: true },
  { cause: 'unknown', title: 'Something went wrong', copy: /contact an administrator/, retry: true },
] as const;

test.each(causes)('cause $cause selects its title and next step', ({ cause, title, copy }) => {
  render(<ErrorAlert cause={cause} />);

  const alert = screen.getByRole('alert');
  expect(alert).toHaveTextContent(title);
  expect(alert).toHaveTextContent(copy);
});

test.each(causes)('cause $cause shows Retry only when it can succeed', ({ cause, retry }) => {
  render(<ErrorAlert cause={cause} retry={() => undefined} />);

  expect(screen.queryByRole('button', { name: 'Retry' }) !== null).toBe(retry);
});

test.each(['compact', 'page', 'panel'] as const)('the %s variant renders a single alert with the cause text', (variant) => {
  render(<ErrorAlert cause="unavailable" variant={variant} retry={() => undefined} />);

  expect(screen.getAllByRole('alert')).toHaveLength(1);
  expect(screen.getByRole('alert')).toHaveTextContent('Service unavailable');
  expect(screen.getByRole('button', { name: 'Retry' })).toBeInTheDocument();
});

test('names the subject in the permission and module copy', () => {
  const { rerender } = render(<ErrorAlert cause="permission-denied" subject="Budgets" />);
  expect(screen.getByRole('alert')).toHaveTextContent('Ask an administrator for access to Budgets');

  rerender(<ErrorAlert cause="module-disabled" subject="Rag" />);
  expect(screen.getByRole('alert')).toHaveTextContent('The Rag module is not enabled');
});

test('an explicit title overrides the cause title', () => {
  render(<ErrorAlert cause="not-found" title="Agent not found" />);

  expect(screen.getByRole('alert')).toHaveTextContent('Agent not found');
});

test('keeps the server message visible for an unknown cause', () => {
  render(<ErrorAlert cause="unknown" message="Name already exists." />);

  expect(screen.getByRole('alert')).toHaveTextContent('Name already exists.');
});

test('keeps the raw message out of the primary copy for a known cause', () => {
  render(<ErrorAlert cause="unavailable" message="Failed to fetch" detail="GET /api/admin/users" traceId="abc-123" />);

  const alert = screen.getByRole('alert');
  const details = alert.querySelector('details') as HTMLDetailsElement;
  expect(details.open).toBe(false);
  expect(details).toHaveTextContent('Failed to fetch');
  expect(details).toHaveTextContent('GET /api/admin/users');
  expect(details).toHaveTextContent('Reference: abc-123');
  expect(alert.textContent?.replace(details.textContent ?? '', '')).not.toContain('Failed to fetch');
});

test('does not render a technical details block without detail or trace id', () => {
  render(<ErrorAlert cause="not-found" />);

  expect(screen.getByRole('alert').querySelector('details')).toBeNull();
});

test('derives cause, subject, detail and trace id from an error object', () => {
  const error = new ApiRequestError("Module 'Rag' is not enabled.", {
    status: 403,
    detail: 'Enable the Rag module.',
    traceId: 'trace-9',
    moduleName: 'Rag',
  });
  render(<ErrorAlert error={error} />);

  const alert = screen.getByRole('alert');
  expect(alert).toHaveTextContent('This module is turned off');
  expect(alert).toHaveTextContent('The Rag module is not enabled');
  expect(alert).toHaveTextContent('Reference: trace-9');
});

test('a network error shows the unavailable state with a retry', () => {
  render(<ErrorAlert error={new TypeError('Failed to fetch')} retry={() => undefined} />);

  expect(screen.getByRole('alert')).toHaveTextContent('Service unavailable');
  expect(screen.getByRole('button', { name: 'Retry' })).toBeInTheDocument();
});

test('old usage without a cause is unchanged', () => {
  render(<ErrorAlert variant="page" title="Crashed" message="The page failed." retry={() => undefined} retryLabel="Reload" />);

  expect(screen.getByRole('alert')).toHaveTextContent('Crashed');
  expect(screen.getByRole('alert')).toHaveTextContent('The page failed.');
  expect(screen.getByRole('button', { name: 'Reload' })).toBeInTheDocument();
  expect(screen.getByRole('alert').querySelector('details')).toBeNull();
});

test('every state names its cause in text, not only by icon or colour', () => {
  for (const { cause, title } of causes) {
    const { unmount } = render(<ErrorAlert cause={cause} />);
    expect(screen.getByRole('alert')).toHaveTextContent(title);
    unmount();
  }
});
