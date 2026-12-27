import { render } from '@testing-library/react';
import { describe, expect, it } from 'vitest';
import { DataTableRows } from './dataTable/DataTableRows';
import type { RowContext } from './dataTable/types';

interface Row { id: string; who: string; reason: string }

const context = {
  keyOf: (row: Row) => row.id,
  label: (row: Row) => row.who,
  isActive: () => false,
  actionsOf: () => [],
  titleOf: undefined,
  open: undefined,
} as unknown as RowContext<Row>;

const column = (role: string, header: string, render: (row: Row) => string | null) => ({ role, priority: 2, column: { header, render } }) as never;

const list = (rows: Row[]) => render(
  <DataTableRows<Row>
    rows={rows}
    ctx={context}
    columns={[column('title', 'Item', (row) => row.id), column('meta', 'Who', (row) => row.who), column('meta', 'Reason', (row) => row.reason || null)]}
  />,
);

const headings = (container: HTMLElement) => Array.from(container.querySelectorAll('.lari-dt-head__meta [data-label]'))
  .map((node) => node.getAttribute('data-label'));

describe('record list column names', () => {
  it('names each column once above the rows', () => {
    const { container } = list([{ id: '1', who: 'Ana', reason: 'late' }, { id: '2', who: 'Bruno', reason: '' }]);

    expect(container.querySelectorAll('.lari-dt-head')).toHaveLength(1);
    expect(headings(container)).toEqual(['Who', 'Reason']);
  });

  it('leaves out a column that is empty on every row', () => {
    const { container } = list([{ id: '1', who: 'Ana', reason: '' }]);

    expect(headings(container)).toEqual(['Who']);
  });
});
