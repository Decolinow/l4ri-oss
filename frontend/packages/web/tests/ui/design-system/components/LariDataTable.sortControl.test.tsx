import { render, screen } from '@testing-library/react';
import { describe, expect, it } from 'vitest';
import { LariDataTable } from '../../../../src/design-system/components/LariDataTable';

const table = (count: number) => (
  <LariDataTable
    layout="rows"
    items={Array.from({ length: count }, (_, index) => ({ id: String(index), name: `Item ${index}` }))}
    getKey={(item) => item.id}
    itemNoun="items"
    aria-label="Items"
    columns={[{ header: 'Name', sortValue: (item) => item.name, render: (item) => item.name }]}
  />
);

describe('the sort control of a list', () => {
  it('is left out when there are fewer than three rows to sort', () => {
    const { rerender } = render(table(0));
    expect(screen.queryByRole('combobox', { name: 'Sort by' })).toBeNull();
    rerender(table(2));
    expect(screen.queryByRole('combobox', { name: 'Sort by' })).toBeNull();
  });

  it('shows from three rows on', () => {
    render(table(3));
    expect(screen.getByRole('combobox', { name: 'Sort by' })).toBeTruthy();
  });
});
