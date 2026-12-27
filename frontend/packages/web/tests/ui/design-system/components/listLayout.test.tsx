import { describe, expect, test } from 'vitest';
import React from 'react';
import { render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { LariDataTable } from '../../../../dist/design-system/components/LariDataTable.js';
import { LariStatusTag } from '../../../../dist/design-system/components/LariStatusTag.js';
import { LariTableTitle } from '../../../../dist/design-system/components/LariTableTitle.js';
import { declaredBy } from '../cascade';

const declared = declaredBy('dist/app/App.css', 'dist/app/chat.css');
const long = 'Recurring monthly invoice for regional distribution services, awaiting review by the finance team.';

interface Row {
  id: string;
}

const rows: Row[] = [{ id: 'one' }];

describe('a list next to long text', () => {
  test('wraps a long title and description inside their cell instead of widening the page', () => {
    render(
      <LariDataTable<Row>
        aria-label="Items"
        layout="table"
        items={rows}
        getKey={(row) => row.id}
        columns={[{ header: 'Description', render: () => <LariTableTitle title={long} description={long} /> }]}
      />,
    );

    const lines = document.querySelectorAll('.lari-table-title .ant-typography-ellipsis-single-line');
    expect(lines).toHaveLength(2);
    lines.forEach((line) => {
      expect(declared(line, 'white-space')).toBe('normal');
      expect(declared(line, 'overflow-wrap')).toBe('anywhere');
    });
  });

  test('keeps the words of the headers, the status cell and its tag whole', () => {
    render(
      <LariDataTable<Row>
        aria-label="Items"
        layout="table"
        items={rows}
        getKey={(row) => row.id}
        columns={[
          { header: 'Description', render: () => long },
          { header: 'Status', kind: 'status', render: () => <LariStatusTag status="Approved" /> },
        ]}
      />,
    );

    const table = screen.getByRole('table');
    const whole = [...table.querySelectorAll('th'), ...table.querySelectorAll('.lari-data-table__cell--status:not(th)'), table.querySelector('.lari-status-tag')!];
    expect(whole.length).toBeGreaterThanOrEqual(4);
    whole.forEach((element) => expect(declared(element, 'overflow-wrap'), element.outerHTML).toBe('normal'));
  });
});

test('the row actions repeated in the detail wrap onto more lines instead of scrolling it sideways', async () => {
  render(
    <LariDataTable<Row>
      aria-label="Items"
      items={rows}
      getKey={(row) => row.id}
      getRowLabel={(row) => row.id}
      columns={[{ header: 'Name', render: (row) => row.id }]}
      detail={{ render: (row) => ({ title: row.id, fields: [] }) }}
      rowActions={() => [
        { key: 'open', label: 'Open the case this item was promoted to', showLabel: true, onClick: () => undefined },
        { key: 'record', label: 'Record disposition', showLabel: true, onClick: () => undefined },
      ]}
    />,
  );
  await userEvent.click(screen.getByRole('button', { name: 'one' }));

  const actions = document.querySelector('.lari-dt-detail__actions .lari-row-actions')!;
  expect(declared(actions, 'flex-wrap')).toBe('wrap');
  expect(declared(actions, 'white-space')).toBe('normal');
});
