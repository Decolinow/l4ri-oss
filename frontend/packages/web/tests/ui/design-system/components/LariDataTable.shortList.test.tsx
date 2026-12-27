import { expect, test } from 'vitest';
import React from 'react';
import { render, screen } from '@testing-library/react';
import { LariDataTable } from '../../../../dist/design-system/components/LariDataTable.js';

const rows = (count: number) => Array.from({ length: count }, (_, index) => ({ id: `row-${index}` }));
const props = {
  getKey: (row: { id: string }) => row.id,
  columns: [{ header: 'Id', render: (row: { id: string }) => row.id }],
  getSearchText: (row: { id: string }) => row.id,
};

test('a list of fewer than 10 items has no search', () => {
  render(<LariDataTable {...props} items={rows(9)} />);
  expect(screen.queryByRole('searchbox')).toBeNull();
});

test('a list of 10 items has a search', () => {
  render(<LariDataTable {...props} items={rows(10)} />);
  expect(screen.getByRole('searchbox', { name: /Search/ })).toBeTruthy();
});

test('a caller can ask for the search on a short list', () => {
  render(<LariDataTable {...props} items={rows(2)} searchMinItems={0} />);
  expect(screen.getByRole('searchbox', { name: /Search/ })).toBeTruthy();
});
