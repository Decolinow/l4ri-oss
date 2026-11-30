import { expect, test, vi } from 'vitest';
import { fireEvent, render, screen } from '@testing-library/react';
import axe from 'axe-core';
import { LariEmptyState } from '../../../../dist/design-system/components/LariEmptyState.js';

test('renders children as before', () => {
  render(<LariEmptyState>Nothing here yet.</LariEmptyState>);

  expect(screen.getByText('Nothing here yet.')).toBeInTheDocument();
  expect(screen.queryByRole('button')).toBeNull();
});

test('renders a title and description', () => {
  render(<LariEmptyState title="No agents yet" description="Create an agent to start a conversation." />);

  expect(screen.getByText('No agents yet')).toBeInTheDocument();
  expect(screen.getByText('Create an agent to start a conversation.')).toBeInTheDocument();
});

test('keeps children next to the title and description', () => {
  render(<LariEmptyState title="No skills">Skills appear here.</LariEmptyState>);

  expect(screen.getByText('No skills')).toBeInTheDocument();
  expect(screen.getByText('Skills appear here.')).toBeInTheDocument();
});

test('renders an action button that calls onClick', () => {
  const onClick = vi.fn();
  render(<LariEmptyState title="No agents yet" action={{ label: 'Create agent', onClick }} />);

  fireEvent.click(screen.getByRole('button', { name: 'Create agent' }));
  expect(onClick).toHaveBeenCalledTimes(1);
});

test('renders an action link when it has an href', () => {
  render(<LariEmptyState title="No data" action={{ label: 'Open settings', href: '/admin/settings' }} />);

  const link = screen.getByRole('link', { name: 'Open settings' });
  expect(link).toHaveAttribute('href', '/admin/settings');
});

test('has no axe violations with title, description and action', async () => {
  const { container } = render(
    <main aria-label="Agents">
      <LariEmptyState title="No agents yet" description="Create one." action={{ label: 'Create agent', onClick: () => undefined }} />
    </main>
  );

  const results = await axe.run(container, { rules: { 'color-contrast': { enabled: false } } });
  expect(results.violations).toEqual([]);
});
