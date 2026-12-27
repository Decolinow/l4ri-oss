import React from 'react';
import { cleanup, render, screen } from '@testing-library/react';
import { afterEach, expect, test } from 'vitest';
import { LariDataTable } from '../../../../dist/design-system/components/LariDataTable.js';

interface Row { id: string }
const rows = (count: number): Row[] => Array.from({ length: count }, (_, index) => ({ id: `r${index}` }));
const columns = [{ header: 'Id', render: (row: Row) => row.id }];

function count(n: number, itemNoun?: string, itemNounSingular?: string) {
  render(
    <LariDataTable items={rows(n)} getKey={(row) => row.id} columns={columns} itemNoun={itemNoun} itemNounSingular={itemNounSingular} />,
  );
  return screen.getByRole('status').textContent;
}

afterEach(cleanup);

test('the live count uses the singular for one row and the plural otherwise', () => {
  expect(count(1)).toBe('1 item');
  cleanup();
  expect(count(2)).toBe('2 items');
  cleanup();
  expect(count(0)).toBe('0 items');
});

test('derives the singular of a plural noun and lets the host say it explicitly', () => {
  expect(count(1, 'runs')).toBe('1 run');
  cleanup();
  expect(count(1, 'memories')).toBe('1 memory');
  cleanup();
  expect(count(1, 'people', 'person')).toBe('1 person');
  cleanup();
  expect(count(3, 'people', 'person')).toBe('3 people');
  cleanup();
  // A noun the host gave in the singular already ("data") is left alone.
  expect(count(1, 'staff')).toBe('1 staff');
});
