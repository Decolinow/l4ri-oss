import { expect, test, vi } from 'vitest';
import { fireEvent, render, screen } from '@testing-library/react';
import { LariAlert as AlertBanner } from '../../../../dist/design-system/components/LariAlert.js';

test('renders an accessible dismissible error alert', () => {
  const onDismiss = vi.fn();

  render(
    <AlertBanner onDismiss={onDismiss}>
      Could not save the configuration.
    </AlertBanner>,
  );

  expect(screen.getByRole('alert')).toHaveTextContent('Could not save the configuration.');
  fireEvent.click(screen.getByRole('button', { name: 'Close alert' }));
  expect(onDismiss).toHaveBeenCalledTimes(1);
});

test('renders an optional standard alert action', () => {
  const onRetry = vi.fn();

  render(<AlertBanner action={{ label: 'Retry', onClick: onRetry }}>Request failed.</AlertBanner>);

  fireEvent.click(screen.getByRole('button', { name: 'Retry' }));
  expect(onRetry).toHaveBeenCalledTimes(1);
});

test('separates the heading from the body so the text reads as two sentences', () => {
  render(
    <AlertBanner tone="warning" heading="Someone else changed this profile.">
      Reload to see their version.
    </AlertBanner>,
  );

  const text = screen.getByRole('alert').textContent ?? '';
  expect(text).toContain('Someone else changed this profile. Reload to see their version.');
  expect(text).not.toContain('profile.Reload');
});
