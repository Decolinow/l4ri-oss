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

test('hideSubtitle drops the line under the title without the caller removing it', () => {
  const { rerender } = render(<LariPageHeader title="Agents" subtitle="Acme Console" />);
  expect(screen.getByText('Acme Console')).toBeInTheDocument();
  rerender(<LariPageHeader title="Agents" subtitle="Acme Console" hideSubtitle />);
  expect(screen.queryByText('Acme Console')).not.toBeInTheDocument();
  expect(document.querySelector('.lari-page-header__subtitle')).toBeNull();
});

test('the primary action stays the last control of the actions, inside its own wrapper', () => {
  render(<LariPageHeader title="Agents" extra={<button type="button">Export</button>} primaryAction={<button type="button">New agent</button>} />);
  const actions = document.querySelector('.lari-page-header__actions')!;
  expect(actions.lastElementChild).toHaveClass('lari-page-header__primary');
  expect(within(actions.lastElementChild as HTMLElement).getByRole('button', { name: 'New agent' })).toBeInTheDocument();
  expect(within(actions as HTMLElement).getAllByRole('button').map((button) => button.textContent)).toEqual(['Export', 'New agent']);
});

test('folds occasional actions behind one "More actions" button', async () => {
  const onExport = vi.fn();
  render(<LariPageHeader title="Companies" menuActions={[{ key: 'export', label: 'Export', onClick: onExport }]} />);

  expect(screen.queryByText('Export')).not.toBeInTheDocument();
  fireEvent.click(screen.getByRole('button', { name: 'More actions' }));
  fireEvent.click(await screen.findByRole('menuitem', { name: 'Export' }));
  expect(onExport).toHaveBeenCalledTimes(1);
});

test('marks the nearest navigable ancestor of a long trail as the one "level above" of a phone', () => {
  const { rerender } = render(
    <LariPageHeader
      title="General settings"
      breadcrumb={[{ label: 'Settings', path: '/admin' }, { label: 'Advanced', path: '/admin/advanced' }, { label: 'Group' }, { label: 'General settings' }]}
    />
  );
  const nav = () => screen.getByRole('navigation', { name: 'Breadcrumb' });
  expect(nav()).toHaveClass('lari-page-header__breadcrumb--up');
  expect(nav().querySelectorAll('.lari-page-header__up')).toHaveLength(1);
  expect(nav().querySelector('.lari-page-header__up')).toHaveTextContent('Advanced');

  rerender(
    <LariPageHeader
      title="Detail"
      back={{ label: 'Back', onClick: () => undefined }}
      breadcrumb={[{ label: 'Settings', path: '/admin' }, { label: 'List', path: '/admin/list' }, { label: 'Detail' }]}
    />
  );
  expect(nav()).toHaveClass('lari-page-header__breadcrumb--short');
  expect(nav().querySelector('.lari-page-header__up')).toBeNull();
});
