import { expect, test, vi } from 'vitest';
import { fireEvent, render, screen } from '@testing-library/react';
import { LariSettingToggle as SettingToggle } from '../../../../dist/design-system/components/LariSettingToggle.js';

test('renders title/description and reports the new checked state', () => {
  const onChange = vi.fn();
  render(
    <SettingToggle
      title="Enable feature"
      description="Turns the feature on for this tenant."
      checked={false}
      onChange={onChange}
    />,
  );

  expect(screen.getByText('Enable feature')).toBeInTheDocument();
  expect(screen.getByText('Turns the feature on for this tenant.')).toBeInTheDocument();

  fireEvent.click(screen.getByRole('switch'));
  expect(onChange).toHaveBeenCalledWith(true);
});

test('respects the disabled flag', () => {
  render(
    <SettingToggle
      title="Enable feature"
      description="Turns the feature on for this tenant."
      checked
      disabled
      onChange={() => undefined}
    />,
  );

  expect(screen.getByRole('switch')).toBeDisabled();
});
