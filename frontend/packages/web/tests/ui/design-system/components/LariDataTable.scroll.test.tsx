import { expect, test } from 'vitest';
import React from 'react';
import fs from 'node:fs';
import path from 'node:path';
import { render, screen } from '@testing-library/react';
import { LariDataTable } from '../../../../dist/design-system/components/LariDataTable.js';

interface Item {
  id: string;
  name: string;
}

const items: Item[] = [
  { id: 'one', name: 'Alpha' },
  { id: 'two', name: 'Beta' },
];

const css = fs.readFileSync(path.resolve(process.cwd(), 'dist/app/App.css'), 'utf8');

function ruleFor(selector: string) {
  const escaped = selector.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
  const match = css.match(new RegExp(`(?:^|\\})\\s*${escaped}\\s*\\{([^}]*)\\}`));
  return match ? match[1] : null;
}

const nameColumn = { header: 'Name', render: (item: Item) => item.name };

test('scrolls inside its own container instead of widening the page', () => {
  const { container } = render(
    <LariDataTable items={items} getKey={(item) => item.id} columns={[nameColumn]} />
  );

  expect(container.querySelector('.lari-data-table')).not.toBeNull();
  const table = container.querySelector('.ant-table-content table, .ant-table-body table') as HTMLElement;
  expect(table.style.width).toBe('max-content');
  expect(table.style.tableLayout).not.toBe('fixed');

  const rule = ruleFor('.lari-data-table');
  expect(rule).toMatch(/min-width:\s*0/);
  expect(rule).toMatch(/max-width:\s*100%/);
});

test('column kinds apply the money, date, text and status presets', () => {
  const { container } = render(
    <LariDataTable
      items={items}
      getKey={(item) => item.id}
      columns={[
        { header: 'Name', kind: 'text', render: (item) => item.name },
        { header: 'Amount', kind: 'money', render: () => '$ 1,234.50' },
        { header: 'Created', kind: 'date', render: () => '2026-01-01' },
        { header: 'State', kind: 'status', render: () => 'Active' },
      ]}
    />
  );

  const amountCell = screen.getAllByText('$ 1,234.50')[0].closest('td')!;
  expect(amountCell).toHaveClass('lari-data-table__cell--money');
  expect(amountCell.style.textAlign).toBe('right');
  expect(screen.getByRole('columnheader', { name: 'Amount' }).style.textAlign).toBe('right');
  expect(screen.getAllByText('2026-01-01')[0].closest('td')).toHaveClass('lari-data-table__cell--date');
  expect(screen.getAllByText('Active')[0].closest('td')).toHaveClass('lari-data-table__cell--status');
  expect(screen.getAllByText('Alpha')[0].closest('td')).toHaveClass('lari-data-table__cell--text');
  expect(container.querySelector('.lari-data-table__text')).not.toBeNull();

  expect(ruleFor('.lari-data-table__cell--money')).toMatch(/font-variant-numeric:\s*tabular-nums/);
  expect(ruleFor('.lari-data-table__cell--date')).toMatch(/white-space:\s*nowrap/);
  expect(ruleFor('.lari-data-table__text')).toMatch(/text-overflow:\s*ellipsis/);
});

test('text columns use a preferred width and expose the value', () => {
  const { container } = render(
    <LariDataTable
      items={[{ id: 'x', name: 'A very long unbroken value that cannot fit' }]}
      getKey={(item) => item.id}
      columns={[{ header: 'Name', kind: 'text', render: (item) => item.name }]}
    />
  );
  expect(screen.getByText('A very long unbroken value that cannot fit')).toHaveClass('lari-data-table__text');
  expect(container.querySelector('.ant-table-header col')?.getAttribute('style')).toContain('width: 160px');
});

test('minWidth overrides the preset preferred width', () => {
  const { container } = render(
    <LariDataTable
      items={items}
      getKey={(item) => item.id}
      columns={[{ header: 'Name', kind: 'text', minWidth: 240, render: (item) => item.name }]}
    />
  );
  expect(container.querySelector('.ant-table-header col')?.getAttribute('style')).toContain('width: 240px');
});

test('actions kind column stays fixed to the right next to scrolling content', () => {
  const { container } = render(
    <LariDataTable
      items={items}
      getKey={(item) => item.id}
      columns={[
        nameColumn,
        { header: 'Row actions', kind: 'actions', render: () => <button type="button">Open</button> },
      ]}
    />
  );
  expect(screen.getByRole('columnheader', { name: 'Row actions' })).toHaveClass('ant-table-cell-fix-end');
  expect(container.querySelectorAll('td.ant-table-cell-fix-end').length).toBe(2);
});

test('built-in Actions column stays fixed to the right with horizontal scroll', () => {
  render(
    <LariDataTable items={items} getKey={(item) => item.id} columns={[nameColumn]} onEdit={() => undefined} />
  );
  expect(screen.getByRole('columnheader', { name: 'Actions' })).toHaveClass('ant-table-cell-fix-end');
});

test('columns without a kind keep their plain rendering', () => {
  const { container } = render(
    <LariDataTable items={items} getKey={(item) => item.id} columns={[nameColumn]} />
  );
  expect(container.querySelector('.lari-data-table__text')).toBeNull();
  expect(screen.getAllByText('Alpha')[0].closest('td')!.className).not.toMatch(/lari-data-table__cell/);
});

test('density compact renders the small antd table', () => {
  const { container, rerender } = render(
    <LariDataTable items={items} getKey={(item) => item.id} columns={[nameColumn]} />
  );
  expect(container.querySelector('.ant-table-medium')).not.toBeNull();
  rerender(
    <LariDataTable density="compact" items={items} getKey={(item) => item.id} columns={[nameColumn]} />
  );
  expect(container.querySelector('.ant-table-small')).not.toBeNull();
});
