import { expect, test } from 'vitest';
import React from 'react';
import fs from 'node:fs';
import path from 'node:path';
import { render, screen } from '@testing-library/react';
import { LariDataTable } from '../../../../dist/design-system/components/LariDataTable.js';
import { readAppStyles } from '../../../appStyles.mjs';

interface Item {
  id: string;
  name: string;
}

const items: Item[] = [
  { id: 'one', name: 'Alpha' },
  { id: 'two', name: 'Beta' },
];

const css = readAppStyles('dist');

function ruleFor(selector: string) {
  const escaped = selector.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
  const match = css.match(new RegExp(`(?:^|\\})\\s*${escaped}\\s*\\{([^}]*)\\}`));
  return match ? match[1] : null;
}

const nameColumn = { header: 'Name', render: (item: Item) => item.name };

test('the list fits its container: it can shrink and has no scroller', () => {
  const { container } = render(
    <LariDataTable items={items} getKey={(item) => item.id} columns={[nameColumn]} />
  );

  expect(container.querySelector('.lari-data-table')).not.toBeNull();
  expect(container.querySelector('table, .ant-table')).toBeNull();
  expect(css).toMatch(/\.lari-dt \{[^}]*min-width:\s*0;[^}]*max-width:\s*100%/);
});

test('column kinds apply the money, date and status presets in the table layout', () => {
  render(
    <LariDataTable
      layout="table"
      containerWidth={1280}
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
  expect(screen.getAllByText('2026-01-01')[0].closest('td')).toHaveClass('lari-data-table__cell--date');
  expect(screen.getAllByText('Active')[0].closest('td')).toHaveClass('lari-data-table__cell--status');
  expect(screen.getAllByText('Alpha')[0].closest('td')).toHaveClass('lari-data-table__cell--text');

  expect(css).toMatch(/\.lari-dt-align-right\s*\{\s*text-align:\s*right/);
  expect(css).toMatch(/\.lari-dt-table \.lari-data-table__cell--money,\s*\.lari-dt-table \.lari-data-table__cell--number\s*\{\s*font-variant-numeric:\s*tabular-nums/);
});

test('text values wrap instead of being cut with an ellipsis', () => {
  const longName = 'A very long unbroken value that cannot fit';
  const { container } = render(
    <LariDataTable
      items={[{ id: 'x', name: longName }]}
      getKey={(item) => item.id}
      columns={[{ header: 'Name', kind: 'text', render: (item) => item.name }]}
    />
  );
  expect(screen.getByText(longName)).toBeInTheDocument();
  expect(container.querySelector('.lari-data-table__text')).toBeNull();
  expect(ruleFor('.lari-dt-value')).toMatch(/overflow-wrap:\s*anywhere/);
});

test('minWidth changes the column budget: a wide column leaves the table layout sooner', () => {
  const columns = [
    nameColumn,
    { header: 'Notes', kind: 'text' as const, render: () => 'n', minWidth: 600, priority: 2 as const },
  ];
  const { rerender } = render(
    <LariDataTable layout="table" containerWidth={700} items={items} getKey={(item) => item.id} columns={columns} />
  );
  expect(screen.queryByRole('columnheader', { name: 'Notes' })).toBeNull();
  rerender(<LariDataTable layout="table" containerWidth={900} items={items} getKey={(item) => item.id} columns={columns} />);
  expect(screen.getByRole('columnheader', { name: 'Notes' })).toBeInTheDocument();
});

test('an actions kind column keeps its own controls and header in the table layout', () => {
  render(
    <LariDataTable
      layout="table"
      containerWidth={1280}
      items={items}
      getKey={(item) => item.id}
      columns={[
        nameColumn,
        { header: 'Row actions', kind: 'actions', render: () => <button type="button">Open</button> },
      ]}
    />
  );
  expect(screen.getByRole('columnheader', { name: 'Row actions' })).toBeInTheDocument();
  expect(screen.getAllByRole('button', { name: 'Open' })).toHaveLength(2);
});

test('the built-in Actions column is a plain column, not pinned', () => {
  render(
    <LariDataTable layout="table" containerWidth={1280} items={items} getKey={(item) => item.id} columns={[nameColumn]} onEdit={() => undefined} />
  );
  const header = screen.getByRole('columnheader', { name: 'Actions' });
  expect(header.className).not.toMatch(/fix/);
});

test('columns without a kind render as plain fields', () => {
  const { container } = render(
    <LariDataTable layout="table" containerWidth={1280} items={items} getKey={(item) => item.id} columns={[nameColumn]} />
  );
  expect(container.querySelector('.lari-data-table__text')).toBeNull();
  expect(screen.getAllByText('Alpha')[0].closest('td')!.className).not.toMatch(/lari-data-table__cell/);
});

test('density compact adds the compact class', () => {
  const { container, rerender } = render(
    <LariDataTable items={items} getKey={(item) => item.id} columns={[nameColumn]} />
  );
  expect(container.querySelector('.lari-dt--compact')).toBeNull();
  rerender(
    <LariDataTable density="compact" items={items} getKey={(item) => item.id} columns={[nameColumn]} />
  );
  expect(container.querySelector('.lari-dt--compact')).not.toBeNull();
});
