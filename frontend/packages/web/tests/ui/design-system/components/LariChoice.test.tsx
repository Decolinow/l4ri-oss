import React from 'react';
import { cleanup, fireEvent, render, screen } from '@testing-library/react';
import { afterEach, describe, expect, test, vi } from 'vitest';
import { LariChoice } from '../../../../dist/design-system/components/LariChoice.js';
import { LariSwitchRow } from '../../../../dist/design-system/components/LariSwitchRow.js';

afterEach(cleanup);

const options = [
  { value: 'compact', label: 'Compact' },
  { value: 'default', label: 'Default' },
  { value: 'comfortable', label: 'Comfortable' },
];

const phone = (matches: boolean) => vi.spyOn(window, 'matchMedia').mockImplementation((query) => ({
  matches, media: query, onchange: null, addEventListener: () => undefined, removeEventListener: () => undefined,
  addListener: () => undefined, removeListener: () => undefined, dispatchEvent: () => false,
}));

describe('LariChoice', () => {
  test('shows the options side by side on a wide screen', () => {
    phone(false);
    render(<LariChoice label="Density" value="default" options={options} onChange={vi.fn()} />);

    expect(screen.getAllByRole('radio')).toHaveLength(3);
  });

  test('picks long options from a list on a phone, instead of stacking buttons', () => {
    phone(true);
    render(<LariChoice label="Density" value="default" options={options} onChange={vi.fn()} />);

    expect(screen.queryByRole('radio')).toBeNull();
    expect(screen.getByRole('combobox', { name: 'Density' })).toBeInTheDocument();
  });
});

describe('LariSwitchRow', () => {
  test('toggles when its words are clicked', () => {
    const onChange = vi.fn();
    render(<LariSwitchRow label="Read aloud" hint="Each answer plays." checked={false} onChange={onChange} />);

    fireEvent.click(screen.getByText('Each answer plays.'));

    expect(onChange).toHaveBeenCalledWith(true);
  });
});
