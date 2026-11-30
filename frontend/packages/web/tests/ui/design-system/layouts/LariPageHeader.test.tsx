import React from 'react';
import { expect, test, vi } from 'vitest';
import { fireEvent, render, screen, within } from '@testing-library/react';
import axe from 'axe-core';
import { LariPageContainer, LariPageHeader } from '../../../../dist/design-system/layouts/index.js';

test('renders the title as the single level-one heading', () => {
  render(<LariPageHeader title="Agents" subtitle="Manage agents" />);
  const headings = screen.getAllByRole('heading');
  expect(headings).toHaveLength(1);
  expect(screen.getByRole('heading', { level: 1, name: 'Agents' })).toBeInTheDocument();
  expect(screen.getByText('Manage agents')).toBeInTheDocument();
});

test('still accepts an eyebrow but no longer requires one', () => {
  const { rerender } = render(<LariPageHeader eyebrow="Billing" title="Companies" />);
  expect(screen.getByText('Billing')).toBeInTheDocument();
  rerender(<LariPageHeader title="Companies" />);
  expect(screen.queryByText('Billing')).not.toBeInTheDocument();
  expect(document.querySelector('.lari-page-header__eyebrow')).toBeNull();
});

test('renders no breadcrumb unless one is supplied', () => {
  render(<LariPageHeader title="Agents" />);
  expect(screen.queryByRole('navigation')).not.toBeInTheDocument();
});

test('renders a labelled breadcrumb landmark with the current page last', () => {
  const navigate = vi.fn();
  render(
    <LariPageHeader
      title="Agents"
      onNavigate={navigate}
      breadcrumb={[
        { label: 'Administration', path: '/admin' },
        { label: 'Knowledge & AI' },
        { label: 'Agents' },
      ]}
    />
  );
  const nav = screen.getByRole('navigation', { name: 'Breadcrumb' });
  const items = within(nav).getAllByRole('listitem');
  expect(items.map((item) => item.textContent)).toEqual(['Administration', 'Knowledge & AI', 'Agents']);
  const current = nav.querySelectorAll('[aria-current="page"]');
  expect(current).toHaveLength(1);
  expect(current[0]).toHaveTextContent('Agents');
  expect(within(nav).getByRole('link', { name: 'Administration' })).toHaveAttribute('href', '/admin');
  expect(within(nav).queryByRole('link', { name: 'Agents' })).toBeNull();
});

test('breadcrumb links navigate through the host callback instead of reloading', () => {
  const navigate = vi.fn();
  render(
    <LariPageHeader
      title="Run trace"
      onNavigate={navigate}
      breadcrumb={[{ label: 'Chat', path: '/' }, { label: 'Run trace' }]}
    />
  );
  fireEvent.click(screen.getByRole('link', { name: 'Chat' }));
  expect(navigate).toHaveBeenCalledWith('/');
});

test('breadcrumb items can carry their own click handler', () => {
  const onClick = vi.fn();
  render(<LariPageHeader title="Detail" breadcrumb={[{ label: 'List', onClick }, { label: 'Detail' }]} />);
  fireEvent.click(screen.getByRole('link', { name: 'List' }));
  expect(onClick).toHaveBeenCalledTimes(1);
});

test('renders the back control, tabs and one primary action', () => {
  const onBack = vi.fn();
  render(
    <LariPageHeader
      title="Agents"
      back={{ label: 'Back to agents', onClick: onBack }}
      primaryAction={<button type="button">New agent</button>}
      extra={<button type="button">Export</button>}
      status={<span>Healthy</span>}
      tabs={<div role="tablist" aria-label="Sections"><button role="tab" aria-selected="true">Overview</button></div>}
    />
  );
  fireEvent.click(screen.getByRole('button', { name: /Back to agents/ }));
  expect(onBack).toHaveBeenCalled();
  expect(screen.getByRole('tab', { name: 'Overview' })).toBeInTheDocument();
  const actions = document.querySelector('.lari-page-header__actions') as HTMLElement;
  expect(actions).not.toBeNull();
  const labels = within(actions).getAllByRole('button').map((button) => button.textContent);
  // The primary action is always last (top-right), after secondary actions.
  expect(labels[labels.length - 1]).toBe('New agent');
  expect(labels).toContain('Export');
  expect(within(actions).getByText('Healthy')).toBeInTheDocument();
});

test('uses stacking structure classes so actions wrap below the title on small screens', () => {
  const { container } = render(
    <LariPageHeader title="Agents" extra={<button type="button">Export</button>} primaryAction={<button type="button">New</button>} />
  );
  const root = container.firstElementChild as HTMLElement;
  expect(root).toHaveClass('lari-page-header');
  const row = root.querySelector('.lari-page-header__row') as HTMLElement;
  expect(row.querySelector('.lari-page-header__heading')).not.toBeNull();
  expect(row.querySelector('.lari-page-header__actions')).not.toBeNull();
});

test('passes className through to the root', () => {
  const { container } = render(<LariPageHeader title="Agents" className="custom" />);
  expect(container.firstElementChild).toHaveClass('lari-page-header', 'custom');
});

test('the full header has no axe violations', async () => {
  const { container } = render(
    <main aria-label="Agents">
      <LariPageHeader
        eyebrow="Admin"
        title="Agents"
        subtitle="Manage agents"
        breadcrumb={[{ label: 'Administration', path: '/admin' }, { label: 'Agents' }]}
        back={{ label: 'Back', onClick: () => undefined }}
        primaryAction={<button type="button">New agent</button>}
        tabs={<div role="tablist" aria-label="Sections"><button role="tab" aria-selected="true">Overview</button></div>}
      />
    </main>
  );
  const results = await axe.run(container, { rules: { 'color-contrast': { enabled: false } } });
  expect(results.violations).toEqual([]);
});

test('LariPageContainer wraps content in the shared width and padding rules', () => {
  const { container } = render(<LariPageContainer className="extra"><p>Body</p></LariPageContainer>);
  expect(container.firstElementChild).toHaveClass('lari-page-container', 'extra');
  expect(screen.getByText('Body')).toBeInTheDocument();
});
