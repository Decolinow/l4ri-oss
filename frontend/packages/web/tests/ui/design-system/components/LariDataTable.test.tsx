import { expect, test, vi } from 'vitest';
import React from 'react';
import fs from 'node:fs';
import path from 'node:path';
import { fireEvent, render, screen, within } from '@testing-library/react';
import { clickRowAction } from '../../rowActionHelper';
import { LariDataTable } from '../../../../dist/design-system/components/LariDataTable.js';

interface Item {
  id: string;
  name: string;
}

const items: Item[] = [
  { id: 'one', name: 'Alpha' },
  { id: 'two', name: 'Beta' },
];

test('keeps row action callbacks and row selection separate', async () => {
  const onEdit = vi.fn();
  const onDelete = vi.fn();
  const onSelect = vi.fn();

  render(
    <LariDataTable
      items={items}
      getKey={(item) => item.id}
      columns={[{ header: 'Name', render: (item) => item.name }]}
      onEdit={onEdit}
      onDelete={onDelete}
      onSelect={onSelect}
    />
  );

  fireEvent.click(screen.getAllByRole('button', { name: 'Edit' })[0]);
  fireEvent.click(screen.getAllByRole('button', { name: 'More actions' })[0]);
  fireEvent.click(within(await screen.findByRole('menu')).getByRole('menuitem', { name: /Delete$/ }));
  fireEvent.click(screen.getByText('Alpha'));

  expect(onEdit).toHaveBeenCalledWith(items[0]);
  expect(onDelete).toHaveBeenCalledWith(items[0]);
  expect(onSelect).toHaveBeenCalledWith(items[0]);
});

test('filters rows and uses antd pagination for larger collections', () => {
  const manyItems = Array.from({ length: 3 }, (_, index) => ({
    id: String(index),
    name: `Item ${index}`,
  }));

  render(
    <LariDataTable
      items={manyItems}
      getKey={(item) => item.id}
      columns={[{ header: 'Name', render: (item) => item.name }]}
      getSearchText={(item) => item.name}
      pageSize={2}
    />
  );

  expect(screen.getByText('Item 0')).toBeInTheDocument();
  expect(screen.getByText('Item 1')).toBeInTheDocument();
  expect(screen.queryByText('Item 2')).not.toBeInTheDocument();
  expect(screen.getByRole('button', { name: 'Next Page' })).toBeInTheDocument();

  fireEvent.change(screen.getByRole('searchbox', { name: /Search/ }), { target: { value: 'Item 2' } });
  expect(screen.getByText('Item 2')).toBeInTheDocument();
  expect(screen.queryByText('Item 0')).not.toBeInTheDocument();
});

test('marks the active row for selectable management lists', () => {
  const { container } = render(
    <LariDataTable
      items={items}
      getKey={(item) => item.id}
      columns={[{ header: 'Name', render: (item) => item.name }]}
      isActive={(item) => item.id === 'two'}
    />
  );

  const activeRow = container.querySelector('tr.lari-data-table__row--active');
  expect(activeRow).toHaveAttribute('aria-selected', 'true');
  expect(screen.getByText('Alpha').closest('tr')).not.toHaveClass('lari-data-table__row--active');
});

test('allows selectable rows to be activated from the keyboard', () => {
  const onSelect = vi.fn();

  render(
    <LariDataTable
      items={items}
      getKey={(item) => item.id}
      columns={[{ header: 'Name', render: (item) => item.name }]}
      onSelect={onSelect}
    />
  );

  const row = screen.getByText('Alpha').closest('tr');
  expect(row).toHaveClass('lari-data-table__row--selectable');
  expect(row).toHaveAttribute('tabindex', '0');
  fireEvent.keyDown(row!, { key: 'Enter' });
  fireEvent.keyDown(row!, { key: ' ' });

  expect(onSelect).toHaveBeenCalledTimes(2);
  expect(onSelect).toHaveBeenLastCalledWith(items[0]);
});

test('a row that only opens the editor is one tab stop: its Edit button, not the row', () => {
  const onEdit = vi.fn();

  render(
    <LariDataTable
      items={items}
      getKey={(item) => item.id}
      columns={[{ header: 'Name', render: (item) => item.name }]}
      onEdit={onEdit}
    />
  );

  const row = screen.getByText('Alpha').closest('tr');
  expect(row).not.toHaveAttribute('tabindex');
  // The pointer shortcut stays.
  fireEvent.click(row!);
  expect(onEdit).toHaveBeenCalledWith(items[0]);
  const stops = Array.from(row!.querySelectorAll<HTMLElement>('button, [tabindex]'))
    .filter((element) => element.getAttribute('tabindex') !== '-1');
  expect(stops).toHaveLength(1);
  expect(stops[0]).toHaveAccessibleName('Edit');
});

test('sortable column headers are keyboard focusable and sort on Enter', () => {
  render(
    <LariDataTable
      items={items}
      getKey={(item) => item.id}
      columns={[{ header: 'Name', render: (item) => item.name, sortValue: (item) => item.name }]}
    />
  );

  const header = screen.getByRole('columnheader', { name: /Name/ });
  expect(header).toHaveClass('ant-table-column-has-sorters');
  expect(header).toHaveAttribute('tabindex', '0');
  expect(header).not.toHaveAttribute('aria-sort', 'ascending');

  fireEvent.keyDown(header, { key: 'Enter', keyCode: 13 });
  expect(header).toHaveAttribute('aria-sort', 'ascending');
});

test('ships a visible focus ring for sortable column headers', () => {
  // jsdom does not compute styles, so assert the shipped rule itself.
  const css = fs.readFileSync(path.resolve(process.cwd(), 'dist/app/App.css'), 'utf8');
  const rule = css.match(/\.ant-table-thead\s*>\s*tr\s*>\s*th\.ant-table-column-has-sorters:focus-visible\s*\{([^}]*)\}/);
  expect(rule).not.toBeNull();
  expect(rule![1]).toMatch(/outline:\s*2px solid/);
});

test('names the row in the edit and delete actions when getRowLabel is provided', async () => {
  const onEdit = vi.fn();
  const onDelete = vi.fn();

  render(
    <LariDataTable
      items={items}
      getKey={(item) => item.id}
      getRowLabel={(item) => item.name}
      columns={[{ header: 'Name', render: (item) => item.name }]}
      onEdit={onEdit}
      onDelete={onDelete}
    />
  );

  expect(screen.queryByRole('button', { name: 'Edit' })).not.toBeInTheDocument();
  const edit = screen.getByRole('button', { name: 'Edit Beta' });
  expect(edit).toHaveAttribute('title', 'Edit Beta');
  // Delete is always in the row menu, named after the row.
  expect(screen.queryByRole('button', { name: 'Delete Beta' })).not.toBeInTheDocument();
  expect(screen.getByRole('button', { name: 'More actions for Alpha' })).toBeInTheDocument();

  await clickRowAction('Delete', 'Beta');
  expect(onDelete).toHaveBeenCalledWith(items[1]);
});

test('renders custom row actions through LariRowActions next to Edit and Delete', () => {
  const onArchive = vi.fn();

  render(
    <LariDataTable
      items={items}
      getKey={(item) => item.id}
      getRowLabel={(item) => item.name}
      columns={[{ header: 'Name', render: (item) => item.name }]}
      onEdit={vi.fn()}
      onDelete={vi.fn()}
      rowActions={(item) => [{ key: 'archive', label: 'Archive', onClick: () => onArchive(item) }]}
    />
  );

  // Three actions overflow: Edit stays inline, Archive and Delete move into the menu.
  expect(screen.getByRole('button', { name: 'Edit Alpha' })).toBeInTheDocument();
  expect(screen.queryByRole('button', { name: 'Delete Alpha' })).not.toBeInTheDocument();
  expect(screen.getByRole('button', { name: 'More actions for Alpha' })).toBeInTheDocument();
});

test('rowActions alone adds an Actions column and does not trigger row selection', () => {
  const onSelect = vi.fn();
  const onRun = vi.fn();

  render(
    <LariDataTable
      items={items}
      getKey={(item) => item.id}
      getRowLabel={(item) => item.name}
      columns={[{ header: 'Name', render: (item) => item.name }]}
      onSelect={onSelect}
      rowActions={(item) => [{ key: 'run', label: 'Run', onClick: () => onRun(item) }]}
    />
  );

  fireEvent.click(screen.getByRole('button', { name: 'Run Beta' }));
  expect(onRun).toHaveBeenCalledWith(items[1]);
  expect(onSelect).not.toHaveBeenCalled();
});

test('hides edit and delete per row through canEdit and canDelete', () => {
  render(
    <LariDataTable
      items={items}
      getKey={(item) => item.id}
      getRowLabel={(item) => item.name}
      columns={[{ header: 'Name', render: (item) => item.name }]}
      onEdit={vi.fn()}
      onDelete={vi.fn()}
      canEdit={(item) => item.id !== 'one'}
      canDelete={(item) => item.id !== 'one'}
    />
  );
  expect(screen.queryByRole('button', { name: 'Edit Alpha' })).not.toBeInTheDocument();
  expect(screen.getByRole('button', { name: 'Edit Beta' })).toBeInTheDocument();
});

test('renders toolbarExtra before the primary new button', () => {
  render(
    <LariDataTable
      items={items}
      getKey={(item) => item.id}
      columns={[{ header: 'Name', render: (item) => item.name }]}
      newLabel="New thing"
      onNew={vi.fn()}
      toolbarExtra={<button type="button">Import</button>}
    />
  );
  const buttons = screen.getAllByRole('button').map((button) => button.textContent);
  expect(buttons.indexOf('Import')).toBeGreaterThanOrEqual(0);
  expect(buttons.indexOf('Import')).toBeLessThan(buttons.findIndex((text) => text?.includes('New thing')));
});

test('adds a class to a row and renders a summary under the rows', () => {
  render(
    <LariDataTable
      items={items}
      getKey={(item) => item.id}
      columns={[{ header: 'Name', render: (item) => item.name }]}
      rowClassName={(item) => (item.id === 'two' ? 'row-overdue' : undefined)}
      summary={(rows) => <tr><td>{`Total ${rows.length}`}</td></tr>}
    />
  );
  expect(screen.getByText('Beta').closest('tr')).toHaveClass('row-overdue');
  expect(screen.getByText('Alpha').closest('tr')).not.toHaveClass('row-overdue');
  expect(screen.getByText('Total 2')).toBeInTheDocument();
});
