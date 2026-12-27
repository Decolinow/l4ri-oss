import { describe, expect, test, vi } from 'vitest';
import React, { useEffect, useState } from 'react';
import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import axe from 'axe-core';
import { LariDataTable } from '../../../../dist/design-system/components/LariDataTable.js';
import { LariRowActions } from '../../../../dist/design-system/components/LariRowActions.js';
import { LariThemeProvider } from '../../../../dist/design-system/theme/index.js';
import { clickRowAction, menuItemName } from '../../rowActionHelper';

interface Row {
  id: string;
  name: string;
  owner?: string;
}

const rows: Row[] = [{ id: 'r1', name: 'Alpha' }];
const base = { items: rows, getKey: (item: Row) => item.id, getRowLabel: (item: Row) => item.name };
const noop = () => undefined;
const wrap = (node: React.ReactNode) => render(<LariThemeProvider>{node}</LariThemeProvider>);

function deferred() {
  let resolve!: () => void;
  const promise = new Promise<void>((done) => { resolve = done; });
  return { promise, resolve };
}

describe('sort direction button', () => {
  const columns = [
    { header: 'Name', render: (item: Row) => item.name, sortValue: (item: Row) => item.name },
    { header: 'Id', render: (item: Row) => item.id },
  ];

  test('starts the sort on the first sortable column instead of staying inert', async () => {
    // The sort control only shows from three rows on.
    wrap(<LariDataTable {...base} items={[...rows, { id: 'r2', name: 'Beta' }, { id: 'r3', name: 'Gamma' }]} columns={columns} />);
    const button = screen.getByRole('button', { name: 'Sort direction' });
    expect(button).not.toHaveAttribute('aria-disabled');
    expect(button).toHaveAccessibleDescription("Showing the list's own order. Activate to sort by Name.");
    await userEvent.click(button);
    expect(button).toHaveAccessibleDescription(/^Ascending\. Activate to reverse\./);
  });

  test('keeps one accessible name and describes the current direction', async () => {
    wrap(<LariDataTable {...base} columns={columns} defaultSort={{ key: 'Name', direction: 'ascend' }} />);
    const button = screen.getByRole('button', { name: 'Sort direction' });
    expect(button).not.toHaveAttribute('aria-disabled');
    expect(button).toHaveAccessibleDescription('Ascending. Activate to reverse.');
    await userEvent.click(button);
    expect(screen.getByRole('button', { name: 'Sort direction' })).toBe(button);
    expect(button).toHaveAccessibleDescription(/^Descending\. Activate to reverse\./);
  });
});

describe('disabled row actions', () => {
  test('a keyboard user sees the reason of a disabled inline action on focus', async () => {
    wrap(<LariRowActions rowLabel="Alpha" actions={[{ key: 'edit', label: 'Edit', disabled: true, disabledReason: 'Locked', onClick: noop }]} />);
    await userEvent.tab();
    expect(screen.getByRole('button', { name: 'Edit Alpha' })).toHaveFocus();
    expect(await screen.findByRole('tooltip')).toHaveTextContent('Locked');
  });

  test('an action that becomes disabled keeps its button and the focus', () => {
    const actions = (disabled: boolean) => [{ key: 'run', label: 'Run', disabled, disabledReason: 'Running', onClick: noop }];
    const view = wrap(<LariRowActions rowLabel="Alpha" actions={actions(false)} />);
    const button = screen.getByRole('button', { name: 'Run Alpha' });
    act(() => button.focus());
    view.rerender(<LariThemeProvider><LariRowActions rowLabel="Alpha" actions={actions(true)} /></LariThemeProvider>);
    expect(screen.getByRole('button', { name: 'Run Alpha' })).toBe(button);
    expect(button).toHaveFocus();
  });

  test('a disabled action in the menu prints its reason and describes itself with it', async () => {
    wrap(
      <LariRowActions
        rowLabel="Alpha"
        actions={[
          { key: 'edit', label: 'Edit', primary: true, onClick: noop },
          { key: 'archive', label: 'Archive', disabled: true, disabledReason: 'Already archived', onClick: noop },
          { key: 'delete', label: 'Delete', danger: true, onClick: noop },
        ]}
      />,
    );
    fireEvent.click(screen.getByRole('button', { name: 'More actions for Alpha' }));
    const item = within(await screen.findByRole('menu')).getByRole('menuitem', { name: menuItemName('Archive') });
    expect(item).toHaveAttribute('aria-disabled', 'true');
    expect(item).toHaveTextContent('Already archived');
    expect(item).toHaveAccessibleDescription('Already archived');
  });
});

describe('a row action in flight', () => {
  test('shows a spinner, stays focused and runs once until it settles', async () => {
    const work = deferred();
    const onClick = vi.fn(() => work.promise);
    wrap(<LariRowActions rowLabel="Alpha" actions={[{ key: 'run', label: 'Run', icon: <span />, onClick }]} />);
    const button = screen.getByRole('button', { name: 'Run Alpha' });
    act(() => button.focus());
    fireEvent.click(button);
    expect(button).toHaveAttribute('aria-busy', 'true');
    expect(button).toHaveClass('ant-btn-loading');
    expect(button).not.toBeDisabled();
    expect(button).toHaveFocus();
    fireEvent.click(button);
    expect(onClick).toHaveBeenCalledTimes(1);
    await act(async () => work.resolve());
    expect(button).not.toHaveAttribute('aria-busy');
    fireEvent.click(button);
    expect(onClick).toHaveBeenCalledTimes(2);
  });

  test('an action from the menu marks the menu button and its item, and leaves the menu usable', async () => {
    const work = deferred();
    const onDelete = vi.fn(() => work.promise);
    wrap(<LariDataTable {...base} columns={[{ header: 'Name', render: (item) => item.name }]} onEdit={noop} onDelete={onDelete} />);
    await clickRowAction('Delete', 'Alpha');
    const more = screen.getByRole('button', { name: 'More actions for Alpha' });
    expect(more).toHaveAttribute('aria-busy', 'true');
    fireEvent.click(more);
    const item = within(await screen.findByRole('menu')).getByRole('menuitem', { name: menuItemName('Delete') });
    await waitFor(() => expect(item).toHaveAttribute('aria-disabled', 'true'));
    await act(async () => work.resolve());
    expect(more).not.toHaveAttribute('aria-busy');
    expect(onDelete).toHaveBeenCalledTimes(1);
  });

  test('the caller can report the work it tracks itself', () => {
    const onClick = vi.fn();
    wrap(<LariRowActions rowLabel="Alpha" actions={[{ key: 'run', label: 'Run', pending: true, onClick }]} />);
    const button = screen.getByRole('button', { name: 'Run Alpha' });
    expect(button).toHaveAttribute('aria-busy', 'true');
    fireEvent.click(button);
    expect(onClick).not.toHaveBeenCalled();
  });

  test('has no axe violations while an action is in flight', async () => {
    const { container } = wrap(<LariRowActions rowLabel="Alpha" actions={[{ key: 'run', label: 'Run', pending: true, onClick: noop }]} />);
    const results = await axe.run(container, { rules: { 'color-contrast': { enabled: false } } });
    expect(results.violations.map((violation) => violation.id)).toEqual([]);
  });
});

describe('cells that draw nothing', () => {
  const Nothing = () => null;
  const columns = [
    { header: 'Name', render: (item: Row) => item.name },
    { header: 'Owner', kind: 'number' as const, render: (item: Row) => <span>{item.owner}</span> },
    { header: 'Note', kind: 'number' as const, render: () => <Nothing /> },
    { header: 'Spaces', kind: 'number' as const, render: () => <><span> </span></> },
    { header: 'Missing', kind: 'number' as const, render: () => null },
  ];

  test('show a dash in the table', () => {
    render(<LariDataTable {...base} columns={columns} containerWidth={1280} />);
    const cells = within(screen.getAllByRole('row')[1]).getAllByRole('cell');
    expect(cells.map((cell) => cell.textContent?.trim())).toEqual(['Alpha', '—', '—', '—', '—']);
  });

  test('show a dash beside the label of a record row, and a plain null field is still left out', () => {
    render(<LariDataTable {...base} columns={columns} layout="rows" />);
    const row = screen.getByRole('listitem');
    expect(within(row).getAllByText('—')).toHaveLength(3);
    expect(within(row).queryByText('Missing')).toBeNull();
  });

  test('keep a value that is only an icon, a named mark or a zero', () => {
    render(
      <LariDataTable
        {...base}
        containerWidth={1280}
        columns={[
          { header: 'Name', render: (item: Row) => item.name },
          { header: 'Icon', kind: 'number', render: () => <svg /> },
          { header: 'Mark', kind: 'number', render: () => <span aria-label="Verified" /> },
          { header: 'Count', kind: 'number', render: () => 0 },
        ]}
      />,
    );
    expect(screen.queryByText('—')).toBeNull();
  });

  test('follow content that a child fills in later', async () => {
    const work = deferred();
    function Late() {
      const [value, setValue] = useState('');
      useEffect(() => { void work.promise.then(() => setValue('Loaded')); }, []);
      return <span>{value}</span>;
    }
    render(<LariDataTable {...base} containerWidth={1280} columns={[columns[0], { header: 'Late', kind: 'number', render: () => <Late /> }]} />);
    expect(screen.getByText('—')).toBeInTheDocument();
    await act(async () => work.resolve());
    await waitFor(() => expect(screen.queryByText('—')).toBeNull());
    expect(screen.getByText('Loaded')).toBeInTheDocument();
  });
});

describe('a title column that is not the first', () => {
  const columns = [
    { header: 'Id', render: (item: Row) => item.id },
    { header: 'Name', role: 'title' as const, render: (item: Row) => item.name },
  ];

  test.each(['table', 'rows'] as const)('is the control that opens the row in the %s layout', async (layout) => {
    const onSelect = vi.fn();
    render(<LariDataTable {...base} columns={columns} layout={layout} containerWidth={1280} onSelect={onSelect} />);
    await userEvent.click(screen.getByRole('button', { name: 'Alpha' }));
    expect(onSelect).toHaveBeenCalledWith(rows[0]);
    expect(screen.queryByRole('button', { name: 'r1' })).toBeNull();
  });
});
