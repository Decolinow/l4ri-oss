import { expect, test, vi } from 'vitest';
import { fireEvent, render, screen } from '@testing-library/react';
import { LariChoiceGroup as ChoiceGroup } from '../../../../dist/design-system/components/LariChoiceGroup.js';

const values = ['lari.read', 'lari.write'];
const labels = { 'lari.read': 'Read', 'lari.write': 'Write' };

test('non-searchable: toggling a checkbox reports (value, checked)', () => {
  const onChange = vi.fn();
  render(
    <ChoiceGroup label="Permissions" values={values} selected={['lari.read']} labels={labels} onChange={onChange} />,
  );

  expect(screen.getByRole('checkbox', { name: 'Read' })).toBeChecked();
  expect(screen.getByRole('checkbox', { name: 'Write' })).not.toBeChecked();

  fireEvent.click(screen.getByRole('checkbox', { name: 'Write' }));
  expect(onChange).toHaveBeenCalledWith('lari.write', true);
});

test('searchable: selecting an option reports (value, checked) via the underlying MultiSelect', async () => {
  const onChange = vi.fn();
  render(
    <ChoiceGroup label="Permissions" values={values} selected={[]} labels={labels} searchable onChange={onChange} />,
  );

  const combo = screen.getByRole('combobox', { name: 'Permissions' });
  fireEvent.mouseDown(combo);
  fireEvent.click(await screen.findByRole('option', { name: 'Write' }));

  expect(onChange).toHaveBeenCalledWith('lari.write', true);
});

test('disabled blocks every checkbox in the plain variant', () => {
  const onChange = vi.fn();
  render(<ChoiceGroup label="Permissions" values={values} selected={[]} labels={labels} disabled onChange={onChange} />);

  expect(screen.getByRole('checkbox', { name: 'Read' })).toBeDisabled();
  fireEvent.click(screen.getByRole('checkbox', { name: 'Read' }));
  expect(onChange).not.toHaveBeenCalled();
});

test('disabled blocks the searchable variant', () => {
  render(<ChoiceGroup label="Permissions" values={values} selected={[]} labels={labels} searchable disabled onChange={vi.fn()} />);

  expect(screen.getByRole('combobox', { name: 'Permissions' })).toBeDisabled();
});

test('compact is reflected on the group', () => {
  const { container } = render(<ChoiceGroup label="Permissions" values={values} selected={[]} compact onChange={vi.fn()} />);

  expect(container.querySelector('.lari-choice-group--compact')).not.toBeNull();
});
