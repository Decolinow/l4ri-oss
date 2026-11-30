import { expect, test, vi } from 'vitest';
import React from 'react';
import { fireEvent, render, screen } from '@testing-library/react';
import { LariEntitySelect as EntitySelect } from '../../../../dist/design-system/components/LariEntitySelect.js';

const items = [
  { id: 'acme', name: 'Acme Import' },
  { id: 'globex', name: 'Globex Trading' },
];

/**
 * LariEntitySelect is an antd Select wrapper. antd doesn't render a native
 * <select> with statically-present <option> elements - options only mount
 * into the DOM once the dropdown is opened - so these tests open it first,
 * and check option text/values via antd's `role="option"` list items instead
 * of `HTMLOptionElement.value`.
 */
test('renders reusable entity options from key and label resolvers', async () => {
  render(
    <EntitySelect
      aria-label="Company"
      items={items}
      getKey={(item) => item.id}
      getLabel={(item) => item.name}
      value=""
      onChange={() => undefined}
    />,
  );

  expect(screen.getByRole('combobox', { name: 'Company' }).closest('.ant-select'))
    .toHaveClass('lari-form-control--full-width');
  fireEvent.mouseDown(screen.getByRole('combobox', { name: 'Company' }));
  expect(await screen.findByRole('option', { name: 'Acme Import' })).toBeInTheDocument();
  // The placeholder is shown in the trigger, but it is not an option users
  // can select from the dropdown.
  expect(screen.queryByRole('option', { name: 'Select an option' })).not.toBeInTheDocument();
});

test('supports an all option and disables an empty entity list', async () => {
  const { rerender } = render(
    <EntitySelect
      aria-label="Company"
      items={items}
      getKey={(item) => item.id}
      getLabel={(item) => item.name}
      includeAll
      value=""
      onChange={() => undefined}
    />,
  );

  fireEvent.mouseDown(screen.getByRole('combobox', { name: 'Company' }));
  expect(await screen.findByRole('option', { name: 'All' })).toBeInTheDocument();

  rerender(
    <EntitySelect
      aria-label="Company"
      items={[]}
      getKey={(item: { id: string }) => item.id}
      getLabel={(item: { id: string }) => item.id}
      value=""
      onChange={() => undefined}
    />,
  );

  expect(screen.getByRole('combobox', { name: 'Company' })).toBeDisabled();
});

test('calls onChange with the selected key as a native-event-shaped value', async () => {
  const onChange = vi.fn();
  render(
    <EntitySelect
      aria-label="Company"
      items={items}
      getKey={(item) => item.id}
      getLabel={(item) => item.name}
      value=""
      onChange={onChange}
    />,
  );

  fireEvent.mouseDown(screen.getByRole('combobox', { name: 'Company' }));
  fireEvent.click(await screen.findByRole('option', { name: 'Globex Trading' }));

  expect(onChange).toHaveBeenCalledWith({ target: { value: 'globex' } });
});
