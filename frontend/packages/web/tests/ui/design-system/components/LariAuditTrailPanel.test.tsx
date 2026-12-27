import { expect, test } from 'vitest';
import React from 'react';
import fs from 'node:fs';
import path from 'node:path';
import { render, screen } from '@testing-library/react';
import { LariAuditTrailPanel } from '../../../../dist/design-system/components/LariAuditTrailPanel.js';
import { readAppStyles } from '../../../appStyles.mjs';

interface Entry {
  id: string;
  at: string;
  target: string;
  amount: string;
}

const entries: Entry[] = [{ id: 'e1', at: '2026-11-01', target: 'x'.repeat(300), amount: '10.00' }];

function renderPanel(props: { entries?: Entry[]; hasMore?: boolean } = {}) {
  return render(
    <LariAuditTrailPanel
      icon={<span />}
      title="Audit"
      description={'d'.repeat(200)}
      isRefreshing={false}
      onRefresh={() => undefined}
      userIdFilter=""
      onUserIdFilterChange={() => undefined}
      onFilterBlur={() => undefined}
      limit={50}
      onLimitChange={() => undefined}
      entries={props.entries ?? entries}
      hasMore={props.hasMore}
      columns={[
        { header: 'Time', kind: 'date', render: (e: Entry) => e.at },
        { header: 'Target', kind: 'text', render: (e: Entry) => e.target },
        { header: 'Amount', kind: 'money', render: (e: Entry) => e.amount },
      ]}
    />
  );
}

test('lists the audit events in the shared list and honours column kinds', () => {
  const { container } = renderPanel();
  expect(container.querySelector('.ant-table')).toBeNull();
  expect(screen.getByRole('table', { name: 'Audit' })).toBeInTheDocument();
  expect(screen.getByText('10.00').closest('td')).toHaveClass('lari-data-table__cell--money');
});

test('keeps what cannot wrap scrolling inside its own region, never the page', () => {
  const { container } = renderPanel();
  expect(container.querySelector('.audit-trail__table')).not.toBeNull();
  const rule = readAppStyles('dist').match(/\.audit-trail__table\s*\{([^}]*)\}/);
  expect(rule).not.toBeNull();
  expect(rule![1]).toMatch(/min-width:\s*0/);
  expect(rule![1]).toMatch(/overflow-x:\s*auto/);
});

test('a trail read page by page with Load more has no pager of its own', () => {
  const many = Array.from({ length: 60 }, (_, index) => ({ ...entries[0], id: `e${index}` }));
  const { container } = renderPanel({ entries: many, hasMore: true });
  expect(container.querySelector('.ant-pagination')).toBeNull();
});
