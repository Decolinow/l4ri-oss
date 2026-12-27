import { describe, expect, test } from 'vitest';
import React from 'react';
import fs from 'node:fs';
import path from 'node:path';
import axe from 'axe-core';
import { render } from '@testing-library/react';
import { LariDataTable } from '../../../../dist/design-system/components/LariDataTable.js';
import { readAppStyles } from '../../../appStyles.mjs';
import {
  KIND_MIN_WIDTH,
  EXPAND_COLUMN_WIDTH,
  planColumns,
  resolveColumns,
  tableFits,
} from '../../../../dist/design-system/components/dataTable/columnPlan.js';

/**
 * Acceptance for "the console never scrolls sideways", at the window widths of the design (390, 768, 992, 1024, 1280, 1920).
 * jsdom has no layout, so this checks what decides the layout: the width budget of each layout at the container width each window
 * leaves for a list inside a card, the markup (no scroller, no fixed width, no cut text) and the stylesheet rules (no overflow-x,
 * no max-content, no pinned column, wrapping text). The same strategy was measured in a real browser; see the gallery section
 * "Adaptive lists" and the measurement script in the docs.
 */

/** [window width, container width inside a page card] from the width budget of the design (sidebar 292, padding 24, card 24). */
const BUDGET: [number, number][] = [[390, 300], [768, 672], [992, 604], [1024, 636], [1280, 892], [1920, 1232]];
/** The narrowest container the lists must support, and a side column of a detail page at 1024. */
const EXTRA_CONTAINERS = [320, 368];
const CONTAINERS = [...BUDGET.map(([, width]) => width), ...EXTRA_CONTAINERS];

interface Row {
  id: string;
  name: string;
  state: string;
  owner: string;
  fingerprint: string;
  tags: string;
  amount: number;
  balance: number;
  when: string;
}

/** Extreme data: a 90 character name, a 60 character word, 5 tags, a 36 character GUID, a 9 digit amount. */
const extreme: Row[] = [
  {
    id: '11111111-2222-3333-4444-555555555555',
    name: 'A campaign name that keeps going and going well past what any sensible layout has room for, 90 chars',
    state: 'PendingApprovalFromTheComplianceTeam',
    owner: 'x'.repeat(60),
    fingerprint: '11111111-2222-3333-4444-555555555555',
    tags: 'one two three four five',
    amount: 123456789,
    balance: -987654321,
    when: '2027-01-12 23:59:59',
  },
  { id: 'b', name: 'Short', state: 'Active', owner: 'Ana', fingerprint: 'ab', tags: 'one', amount: 1, balance: 2, when: '2027-01-13' },
];

const textColumns = [
  { header: 'Name', render: (row: Row) => row.name, sortValue: (row: Row) => row.name },
  { header: 'Status', render: (row: Row) => row.state },
  { header: 'Owner', render: (row: Row) => row.owner },
  { header: 'Tags', render: (row: Row) => row.tags },
  { header: 'Created', kind: 'date' as const, render: (row: Row) => row.when },
];

const numericColumns = [
  { header: 'Period', render: (row: Row) => row.name },
  { header: 'Result', kind: 'money' as const, priority: 1 as const, render: (row: Row) => `R$ ${row.amount.toLocaleString('en-US')}` },
  { header: 'Balance', kind: 'money' as const, render: (row: Row) => String(row.balance) },
  { header: 'Revenue', kind: 'money' as const, render: (row: Row) => String(row.amount) },
  { header: 'Expense', kind: 'money' as const, render: (row: Row) => String(row.amount) },
  { header: 'Entries', kind: 'number' as const, render: (row: Row) => row.tags.length },
  { header: 'Closed', kind: 'date' as const, render: (row: Row) => row.when },
];

const common = { items: extreme, getKey: (row: Row) => row.id, getRowLabel: (row: Row) => row.name.slice(0, 20) };
const actions = { onEdit: () => undefined, onDelete: () => undefined, rowActions: () => [{ key: 'run', label: 'Run', onClick: () => undefined }] };

const css = readAppStyles('dist').replace(/\/\*[\s\S]*?\*\//g, '');

/** Every rule of the stylesheet whose selector list mentions the adaptive list classes. */
function adaptiveRules(): { selector: string; body: string }[] {
  return [...css.matchAll(/([^{}@]+)\{([^{}]*)\}/g)]
    .map((match) => ({ selector: match[1].trim(), body: match[2] }))
    .filter(({ selector }) => /\.lari-dt\b|\.lari-dt[-_]/.test(selector));
}

describe.each(CONTAINERS)('container width %i px', (width) => {
  test('record rows: no scroller, no fixed width, wrapping text', () => {
    const { container } = render(<LariDataTable {...common} columns={textColumns} {...actions} containerWidth={width} />);
    assertNoScrollMarkup(container);
    expect(container.querySelector('ul.lari-dt-rows')).not.toBeNull();
  });

  test('priority table: no scroller and the kept columns fit the container', () => {
    const { container } = render(<LariDataTable {...common} columns={numericColumns} {...actions} containerWidth={width} layout="table" />);
    assertNoScrollMarkup(container);
    const resolved = resolveColumns(numericColumns);
    if (!tableFits(resolved, width, KIND_MIN_WIDTH.actions + EXPAND_COLUMN_WIDTH)) {
      // The kept columns would starve the title: the list is shown as record rows instead of a squeezed table.
      expect(container.querySelector('table')).toBeNull();
      expect(container.querySelector('ul.lari-dt-rows')).not.toBeNull();
      return;
    }
    const plan = planColumns(resolved.filter((entry) => entry.role !== 'actions'), width, KIND_MIN_WIDTH.actions + EXPAND_COLUMN_WIDTH);
    const priorityOne = plan.visible.filter((entry) => entry.priority === 1);
    // Text of priority 1 wraps, so only the columns that cannot wrap count against the width.
    const unbreakable = priorityOne.filter((entry) => entry.column.kind && entry.column.kind !== 'text' && entry.column.kind !== 'status');
    const nonBreaking = unbreakable.reduce((sum, entry) => sum + entry.minWidth, 0) + KIND_MIN_WIDTH.actions + EXPAND_COLUMN_WIDTH;
    expect(nonBreaking).toBeLessThanOrEqual(width);
    // Everything that stays beyond priority 1 was admitted only because its budget fits.
    const budget = plan.visible.reduce((sum, entry) => sum + entry.minWidth, 0) + KIND_MIN_WIDTH.actions + EXPAND_COLUMN_WIDTH;
    if (plan.visible.some((entry) => entry.priority > 1)) expect(budget).toBeLessThanOrEqual(width);
    // What left is reachable, not lost.
    const rendered = container.querySelectorAll('thead th').length;
    expect(rendered).toBeGreaterThanOrEqual(plan.visible.length);
  });

  test('master-detail: the list never needs the width of the panel it is docked beside', () => {
    const { container } = render(
      <LariDataTable
        {...common}
        columns={textColumns}
        {...actions}
        containerWidth={width}
        detail={{ render: (row: Row) => ({ title: row.name, fields: [['Fingerprint', row.fingerprint]] }) }}
      />,
    );
    assertNoScrollMarkup(container);
    expect(container.querySelector('aside.lari-dt-detail') !== null).toBe(width >= 960);
  });

  test('every adaptive state passes the accessibility rules axe can check without layout', async () => {
    const states = [
      <LariDataTable key="rows" {...common} columns={textColumns} {...actions} containerWidth={width} aria-label="Rows" />,
      <LariDataTable key="table" {...common} columns={numericColumns} {...actions} containerWidth={width} layout="table" aria-label="Table" />,
      <LariDataTable key="loading" {...common} columns={textColumns} containerWidth={width} state={{ status: 'loading' }} />,
      <LariDataTable key="error" {...common} columns={textColumns} containerWidth={width} state={{ status: 'error', error: 'Failed', onRetry: () => undefined }} />,
      <LariDataTable key="empty" {...common} items={[]} columns={textColumns} containerWidth={width} state={{ status: 'ready', empty: { title: 'Nothing yet' } }} />,
    ];
    for (const element of states) {
      const { container, unmount } = render(<main>{element}</main>);
      const result = await axe.run(container, { rules: { 'color-contrast': { enabled: false }, region: { enabled: false } } });
      expect(result.violations.map((violation) => `${violation.id}: ${violation.nodes.length}`), String(element.key)).toEqual([]);
      unmount();
    }
  });
});

function assertNoScrollMarkup(container: HTMLElement) {
  expect(container.querySelector('.ant-table, .ant-table-content, .ant-table-body, .ant-table-sticky-scroll')).toBeNull();
  const withStyle = [...container.querySelectorAll<HTMLElement>('[style]')].filter((node) => /overflow|width|table-layout/.test(node.getAttribute('style') ?? ''));
  expect(withStyle.map((node) => node.outerHTML.slice(0, 80))).toEqual([]);
  // Nothing in the list is a keyboard-focusable scroll region.
  expect(container.querySelector('[tabindex][class*="scroll"]')).toBeNull();
}

describe('stylesheet contract', () => {
  const rules = adaptiveRules();

  test('the adaptive classes exist in the shipped stylesheet', () => {
    expect(rules.length).toBeGreaterThan(30);
  });

  test('no rule of the adaptive lists scrolls, pins or fixes a width', () => {
    const offenders = rules.filter(({ body }) =>
      /overflow(-x)?\s*:\s*(auto|scroll)/.test(body)
      || /width\s*:\s*max-content/.test(body)
      || /position\s*:\s*(fixed)/.test(body)
      || /(^|[;\s])min-width\s*:\s*[1-9]\d*px/.test(body));
    // The Sort by select keeps a 160 px floor on purpose (it wraps to its own line in a narrow toolbar): it is the only exception.
    const unexplained = offenders.filter(({ selector }) => !selector.includes('.lari-dt-sort-control__select'));
    expect(unexplained.map((rule) => rule.selector)).toEqual([]);
  });

  test('the only sticky element is the vertical detail panel', () => {
    const sticky = rules.filter(({ body }) => /position\s*:\s*sticky/.test(body)).map(({ selector }) => selector);
    expect(sticky).toEqual(['.lari-dt-detail']);
  });

  test('text wraps: values, titles and cells break long words, and only numbers, dates and actions never wrap', () => {
    const rule = (selector: string) => rules.filter((entry) => entry.selector.split(',').map((part) => part.trim()).includes(selector)).map((entry) => entry.body).join(';');
    for (const selector of ['.lari-dt-value', '.lari-dt-title__line', '.lari-dt-title__control']) {
      expect(rule(selector), selector).toMatch(/overflow-wrap\s*:\s*anywhere/);
    }
    expect(rule('.lari-dt-table td')).toMatch(/overflow-wrap\s*:\s*anywhere/);
    const nowrap = rules.filter(({ body }) => /white-space\s*:\s*nowrap/.test(body)).flatMap(({ selector }) => selector.split(',').map((part) => part.trim()));
    expect(nowrap.sort()).toEqual([
      // A badge is one line: the `anywhere` of the tag would squeeze it to one letter a line.
      '.lari-dt-row .lari-dt-chip-label',
      '.lari-dt-row .lari-status-tag.ant-tag',
      '.lari-dt-row__pair--money dd',
      '.lari-dt-row__status .ant-tag',
      '.lari-dt-table .lari-data-table__cell--actions',
      '.lari-dt-table .lari-data-table__cell--date',
      '.lari-dt-table .lari-data-table__cell--money',
      '.lari-dt-table .lari-data-table__cell--number',
      // The column names of the wide tiers are visually hidden (1px, for screen readers): nothing is drawn to wrap.
      ".lari-dt[data-list-tier='lg'] .lari-dt-row__pair dt",
      ".lari-dt[data-list-tier='md'] .lari-dt-row__pair dt",
    ].sort());
  });

  test('touch targets are 44 px for coarse pointers and windows up to 768 px, 32 px otherwise', () => {
    expect(css).toMatch(/--lari-dt-target:\s*32px/);
    expect(css).toMatch(/@media \(pointer: coarse\), \(max-width: 768px\)\s*\{\s*\.lari-dt\s*\{\s*--lari-dt-target:\s*44px/);
    const touch = rules.find(({ selector }) => selector.includes('.lari-dt .lari-dt-chip'));
    expect(touch?.body).toMatch(/min-height\s*:\s*var\(--lari-dt-target\)/);
  });

  test('animations respect prefers-reduced-motion', () => {
    expect(css).toMatch(/@media \(prefers-reduced-motion: reduce\)\s*\{\s*\.lari-dt-skeleton__row\s*\{\s*animation:\s*none/);
  });

  test('component source no longer asks antd for sideways scrolling', () => {
    const source = fs.readFileSync(path.resolve(process.cwd(), 'src/design-system/components/LariDataTable.tsx'), 'utf8')
      + fs.readdirSync(path.resolve(process.cwd(), 'src/design-system/components/dataTable'))
        .map((file) => fs.readFileSync(path.resolve(process.cwd(), 'src/design-system/components/dataTable', file), 'utf8')).join('\n');
    // The compatibility export of the scroll props is documented as deprecated; the component itself must not spread them.
    expect(source).not.toMatch(/\{\.\.\.LARI_TABLE_SCROLL_PROPS\}/);
    expect(source).not.toMatch(/fixed:\s*'right'/);
    expect(source).not.toMatch(/<Table\b/);
  });
});
