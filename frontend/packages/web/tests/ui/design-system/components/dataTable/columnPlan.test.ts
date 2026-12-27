import { describe, expect, test } from 'vitest';
import {
  chooseLayout,
  compareSortValues,
  planColumns,
  resolveColumns,
  tableFits,
  tierFor,
} from '../../../../../dist/design-system/components/dataTable/columnPlan.js';

const col = (header: string, extra: Record<string, unknown> = {}) => ({ header, render: () => null, ...extra });

describe('resolveColumns', () => {
  test('derives roles and priorities from the kind, so existing call sites need no change', () => {
    const resolved = resolveColumns([
      col('Name'),
      col('State'),
      col('Created', { kind: 'date' }),
      col('Budget', { kind: 'money' }),
      col('Notes'),
      col('Total', { kind: 'money' }),
    ]);
    expect(resolved.map((entry) => [entry.column.header, entry.role, entry.priority])).toEqual([
      ['Name', 'title', 1],
      ['State', 'status', 1],
      ['Created', 'meta', 2],
      ['Budget', 'meta', 2],
      ['Notes', 'meta', 3],
      ['Total', 'meta', 1],
    ]);
  });

  test('a kind of status is the status even when the header is something else', () => {
    const resolved = resolveColumns([col('Agent'), col('Health', { kind: 'status' })]);
    expect(resolved[1].role).toBe('status');
    expect(resolved[1].priority).toBe(1);
  });

  test('explicit role and priority win over the derivation', () => {
    const resolved = resolveColumns([
      col('Name'),
      col('Hash', { role: 'detail', priority: 3 }),
      col('When', { kind: 'date', priority: 1 }),
    ]);
    expect(resolved[1].role).toBe('detail');
    expect(resolved[2].priority).toBe(1);
  });

  test('a legacy actions column is its own role and the title is the first data column', () => {
    const resolved = resolveColumns([col('Open', { kind: 'actions' }), col('Name'), col('Size', { kind: 'number' })]);
    expect(resolved[0].role).toBe('actions');
    expect(resolved[1].role).toBe('title');
    expect(resolved[2].priority).toBe(1);
  });

  test('minWidth defaults to the preset of the kind and can be overridden', () => {
    const resolved = resolveColumns([col('Name'), col('Date', { kind: 'date' }), col('Money', { kind: 'money', minWidth: 140 })]);
    expect(resolved.map((entry) => entry.minWidth)).toEqual([160, 112, 140]);
  });
});

describe('chooseLayout', () => {
  const numeric = [col('Period'), col('Amount', { kind: 'money' }), col('Date', { kind: 'date' })] as never[];
  const texty = [col('Name'), col('State', { kind: 'status' }), col('Owner')] as never[];

  test('auto picks the table for mostly numeric columns and the record row otherwise', () => {
    expect(chooseLayout('auto', numeric, false)).toBe('table');
    expect(chooseLayout('auto', texty, false)).toBe('rows');
  });

  test('a detail configuration means record rows plus the panel', () => {
    expect(chooseLayout('auto', numeric, true)).toBe('rows');
  });

  test('an explicit layout is never overridden', () => {
    expect(chooseLayout('rows', numeric, false)).toBe('rows');
    expect(chooseLayout('table', texty, false)).toBe('table');
  });
});

describe('planColumns', () => {
  const columns = resolveColumns([
    col('Period'),
    col('Result', { kind: 'money', priority: 1 }),
    col('Balance', { kind: 'money', priority: 2 }),
    col('Revenue', { kind: 'money', priority: 2 }),
    col('Expense', { kind: 'money', priority: 3 }),
    col('Entries', { kind: 'number', priority: 3 }),
  ]);
  const headers = (plan: { visible: { column: { header: string } }[] }) => plan.visible.map((entry) => entry.column.header);

  test('priority 1 never leaves, even below its own budget', () => {
    const plan = planColumns(columns, 100, 0);
    expect(headers(plan)).toEqual(['Period', 'Result']);
    expect(plan.demoted).toHaveLength(4);
  });

  test('columns leave from the lowest priority up as the container narrows', () => {
    const wide = planColumns(columns, 1200, 44);
    expect(wide.demoted).toHaveLength(0);
    const medium = planColumns(columns, 600, 44);
    expect(headers(medium)).toEqual(['Period', 'Result', 'Balance', 'Revenue']);
    expect(medium.demoted.map((entry) => entry.column.header)).toEqual(['Expense', 'Entries']);
  });

  test('the walk stops at the first column that does not fit', () => {
    // Period 160 + Result 112 + reserved 44 = 316; Balance 112 fits at 430, Revenue would exceed it and ends the walk.
    const plan = planColumns(columns, 430, 44);
    expect(headers(plan)).toEqual(['Period', 'Result', 'Balance']);
  });

  test('visible columns keep their original order', () => {
    const plan = planColumns(columns, 700, 44);
    expect(plan.visible.map((entry) => entry.index)).toEqual([...plan.visible.map((entry) => entry.index)].sort((a, b) => a - b));
  });

  test('actions columns are not part of the plan', () => {
    const withActions = resolveColumns([col('Name'), col('Open', { kind: 'actions' })]);
    expect(planColumns(withActions, 500, 0).visible).toHaveLength(1);
  });
});

describe('tierFor and compareSortValues', () => {
  test('tiers follow the 520 / 860 / 960 container breakpoints', () => {
    expect([319, 390, 519, 520, 768, 859, 860, 959, 960, 1232].map(tierFor)).toEqual(
      ['xs', 'xs', 'xs', 'sm', 'sm', 'sm', 'md', 'md', 'lg', 'lg'],
    );
  });

  test('empty values sort first and numbers compare numerically', () => {
    expect(compareSortValues(null, 1)).toBeLessThan(0);
    expect(compareSortValues(2, undefined)).toBeGreaterThan(0);
    expect(compareSortValues(2, 10)).toBeLessThan(0);
    expect(compareSortValues('b', 'a')).toBeGreaterThan(0);
  });
});

describe('tableFits', () => {
  const wide = resolveColumns([
    col('Case'),
    col('Status', { kind: 'status' }),
    col('Amount', { kind: 'money', priority: 1 }),
    col('Exposure', { kind: 'money', priority: 1 }),
    col('Opened', { kind: 'date', priority: 1 }),
  ]);

  test('a table whose priority 1 columns exceed the container does not fit', () => {
    // The other priority 1 columns need 96 + 112 + 112 + 112 = 432, the actions and the toggle 136, and the title keeps 120.
    expect(tableFits(wide, 349, 136)).toBe(false);
    expect(tableFits(wide, 687, 136)).toBe(false);
    expect(tableFits(wide, 688, 136)).toBe(true);
  });

  test('lower priority columns do not count, they move to the row detail', () => {
    const plan = resolveColumns([col('Case'), col('Amount', { kind: 'money', priority: 1 }), col('Opened', { kind: 'date' }), col('Notes')]);
    expect(tableFits(plan, 120 + 112 + 44, 44)).toBe(true);
    expect(tableFits(plan, 120 + 112 + 43, 44)).toBe(false);
  });
});
