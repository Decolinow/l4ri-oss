import React, { useState } from 'react';
import { cleanup, fireEvent, render, screen } from '@testing-library/react';
import { afterEach, expect, test } from 'vitest';
import { LariDataTable } from '../../../../dist/design-system/components/LariDataTable.js';
import { LariUrlStateProvider } from '../../../../dist/design-system/components/dataTable/urlState.js';

interface Row { id: string; kind: string }
const rows: Row[] = Array.from({ length: 60 }, (_, index) => ({ id: `row-${index}`, kind: index % 2 ? 'odd' : 'even' }));
const columns = [{ header: 'Id', render: (row: Row) => row.id }];

function Host({ initial, keys }: { initial: string; keys: string[] }) {
  const [search, setSearch] = useState(initial);
  return (
    <LariUrlStateProvider value={{ search, onSearchChange: setSearch }}>
      <output data-testid="url">{search}</output>
      {keys.map((key) => (
        <LariDataTable
          key={key}
          stateKey={key}
          aria-label={key}
          items={rows}
          getKey={(row) => row.id}
          columns={columns}
          layout="rows"
          getSearchText={(row) => row.id}
          searchMinItems={0}
          searchPlaceholder={`Search ${key}`}
          chipFilter={{ label: `${key} kind`, get: (row) => row.kind, options: [{ value: 'odd', label: 'Odd' }, { value: 'even', label: 'Even' }] }}
        />
      ))}
    </LariUrlStateProvider>
  );
}

afterEach(cleanup);

test('search, chip filter and page go to the URL under the stateKey prefix', () => {
  render(<Host initial="" keys={['runs']} />);
  fireEvent.click(screen.getByTitle('2').querySelector('a') as HTMLElement);
  expect(screen.getByTestId('url').textContent).toBe('runs.page=2');
  fireEvent.change(screen.getByLabelText('Search runs'), { target: { value: 'row-1' } });
  // A new search returns to the first page.
  expect(screen.getByTestId('url').textContent).toBe('runs.q=row-1');
  fireEvent.click(screen.getByRole('button', { name: /^Odd/ }));
  expect(screen.getByTestId('url').textContent).toBe('runs.q=row-1&runs.filter=odd');
});

test('the list restores search, filter and page from the URL', () => {
  render(<Host initial="runs.q=row-1&runs.filter=odd&runs.page=1" keys={['runs']} />);
  expect((screen.getByLabelText('Search runs') as HTMLInputElement).value).toBe('row-1');
  expect(screen.getByRole('button', { name: /^Odd/ }).getAttribute('aria-pressed')).toBe('true');
  expect(screen.getByText('row-11')).toBeTruthy();
  expect(screen.queryByText('row-10')).toBeNull();
  cleanup();
  render(<Host initial="runs.page=2" keys={['runs']} />);
  expect(screen.getByText('row-25')).toBeTruthy();
  expect(screen.queryByText('row-0')).toBeNull();
});

test('a page past the end is clamped and an unknown filter is ignored', () => {
  render(<Host initial="runs.page=99&runs.filter=nope" keys={['runs']} />);
  expect(screen.getByText('row-59')).toBeTruthy();
  expect(screen.getByRole('button', { name: /^All/ }).getAttribute('aria-pressed')).toBe('true');
});

test('two lists on one page keep separate state', () => {
  render(<Host initial="" keys={['a', 'b']} />);
  fireEvent.change(screen.getByLabelText('Search a'), { target: { value: 'row-5' } });
  fireEvent.change(screen.getByLabelText('Search b'), { target: { value: 'row-7' } });
  expect(screen.getByTestId('url').textContent).toBe('a.q=row-5&b.q=row-7');
  expect((screen.getByLabelText('Search a') as HTMLInputElement).value).toBe('row-5');
  expect((screen.getByLabelText('Search b') as HTMLInputElement).value).toBe('row-7');
});

test('without a stateKey the list keeps its state in memory and leaves the URL alone', () => {
  render(
    <Host initial="other=1" keys={[]} />,
  );
  cleanup();
  render(
    <LariUrlStateProvider value={{ search: 'other=1', onSearchChange: () => { throw new Error('URL written'); } }}>
      <LariDataTable
        items={rows}
        getKey={(row) => row.id}
        columns={columns}
        layout="rows"
        getSearchText={(row) => row.id}
        searchMinItems={0}
        searchPlaceholder="Search"
      />
    </LariUrlStateProvider>,
  );
  fireEvent.change(screen.getByLabelText('Search'), { target: { value: 'row-3' } });
  expect((screen.getByLabelText('Search') as HTMLInputElement).value).toBe('row-3');
});

test('a stateKey without a host provider keeps the state in memory', () => {
  render(
    <LariDataTable stateKey="runs" items={rows} getKey={(row) => row.id} columns={columns} layout="rows" getSearchText={(row) => row.id} searchMinItems={0} searchPlaceholder="Search" />,
  );
  fireEvent.change(screen.getByLabelText('Search'), { target: { value: 'row-3' } });
  expect((screen.getByLabelText('Search') as HTMLInputElement).value).toBe('row-3');
});
