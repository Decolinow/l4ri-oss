import { expect, test, vi } from 'vitest';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { LariMultiSelect as MultiSelect } from '../../../../dist/design-system/components/LariMultiSelect.js';

const options = [
  { value: 'acme', label: 'Acme Import', searchText: 'Acme Import logistics' },
  { value: 'globex', label: 'Globex Trading', searchText: 'Globex Trading wholesale' },
];

/**
 * LariMultiSelect is an antd Select in multiple/tags mode. Interaction model
 * differs from the old custom dropdown: no "button" trigger role (it's a
 * combobox, like antd's single Select), no "N selected" text summary
 * (antd renders selected items as tag chips instead - a UX improvement,
 * not preserved deliberately), and typing filters in place rather than via
 * a separate search input.
 */
test('filters options and emits opaque selected values', async () => {
  const onChange = vi.fn();

  render(<MultiSelect aria-label="Companies" options={options} value={[]} onChange={onChange} />);

  const combo = screen.getByRole('combobox', { name: 'Companies' });
  expect(combo.closest('.ant-select')).toHaveClass('lari-form-control--full-width');
  fireEvent.mouseDown(combo);
  expect(await screen.findByRole('option', { name: 'Acme Import' })).toBeInTheDocument();
  expect(screen.getByRole('option', { name: 'Globex Trading' })).toBeInTheDocument();
  expect(document.querySelector('.multi-select')).toBeNull();
  expect(document.querySelector('[class*="multi-select__"]')).toBeNull();

  await userEvent.type(combo, 'logistics');
  await waitFor(() => expect(screen.getByRole('option', { name: 'Acme Import' })).toBeInTheDocument());
  expect(screen.queryByRole('option', { name: 'Globex Trading' })).not.toBeInTheDocument();

  fireEvent.click(screen.getByRole('option', { name: 'Acme Import' }));
  await waitFor(() => expect(onChange).toHaveBeenCalledWith(['acme']));
});

test('renders selections as tag chips when every tag fits', () => {
  render(<MultiSelect aria-label="Companies" maxTagCount={5} options={options} value={['acme', 'globex']} onChange={() => undefined} />);

  const combo = screen.getByRole('combobox', { name: 'Companies' });
  expect(combo.closest('.ant-select')).toHaveTextContent('Acme Import');
  expect(combo.closest('.ant-select')).toHaveTextContent('Globex Trading');
});

test('folds the tags that do not fit into one counter by default, and keeps a usable minimum width class', () => {
  // jsdom has no layout, so every tag overflows once the value changes: the counter proves `maxTagCount="responsive"` is on.
  const { rerender } = render(<MultiSelect aria-label="Companies" options={options} value={[]} onChange={() => undefined} />);
  rerender(<MultiSelect aria-label="Companies" options={options} value={['acme', 'globex']} onChange={() => undefined} />);

  const select = screen.getByRole('combobox', { name: 'Companies' }).closest('.ant-select') as HTMLElement;
  expect(select).toHaveTextContent('+ 1 ...');
  expect(select).toHaveClass('lari-multi-select', 'lari-form-control', 'lari-form-control--full-width');
});

test('can add a custom value when enabled', async () => {
  const onChange = vi.fn();

  render(<MultiSelect aria-label="Tags" allowCustomValues options={[]} value={[]} onChange={onChange} />);

  const combo = screen.getByRole('combobox', { name: 'Tags' });
  await userEvent.type(combo, 'new-tag');
  fireEvent.click(await screen.findByRole('option', { name: 'new-tag' }));

  await waitFor(() => expect(onChange).toHaveBeenCalledWith(['new-tag']));
});
