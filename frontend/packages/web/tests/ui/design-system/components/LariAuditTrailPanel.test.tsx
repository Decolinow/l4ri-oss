import { expect, test } from 'vitest';
import React from 'react';
import fs from 'node:fs';
import path from 'node:path';
import { render, screen } from '@testing-library/react';
import { LariAuditTrailPanel } from '../../../../dist/design-system/components/LariAuditTrailPanel.js';

interface Entry {
  id: string;
  at: string;
  target: string;
  amount: string;
}

const entries: Entry[] = [{ id: 'e1', at: '2026-11-01', target: 'x'.repeat(300), amount: '10.00' }];

function renderPanel() {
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
      entries={entries}
      columns={[
        { header: 'Time', kind: 'date', render: (e: Entry) => e.at },
        { header: 'Target', kind: 'text', render: (e: Entry) => e.target },
        { header: 'Amount', kind: 'money', render: (e: Entry) => e.amount },
      ]}
    />
  );
}

test('scrolls the audit table inside the card and honours column kinds', () => {
  const { container } = renderPanel();
  const table = container.querySelector('.ant-table-content table, .ant-table-body table') as HTMLElement;
  expect(table.style.width).toBe('max-content');
  expect(screen.getByText('10.00').closest('td')).toHaveClass('lari-data-table__cell--money');
  expect(container.querySelector('.lari-data-table__text')).not.toBeNull();
});

test('wraps long unbroken strings instead of widening the card', () => {
  const { container } = renderPanel();
  expect(container.querySelector('.lari-audit-trail')).not.toBeNull();
  const css = fs.readFileSync(path.resolve(process.cwd(), 'dist/app/App.css'), 'utf8');
  const rule = css.match(/\.lari-audit-trail\s*\{([^}]*)\}/);
  expect(rule).not.toBeNull();
  expect(rule![1]).toMatch(/min-width:\s*0/);
  expect(rule![1]).toMatch(/overflow-wrap:\s*anywhere/);
});
