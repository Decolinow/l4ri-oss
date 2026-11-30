import { expect, test, vi } from 'vitest';
import React from 'react';
import { fireEvent, render, screen } from '@testing-library/react';
import { LariDrawer } from '../../../../dist/design-system/components/LariDrawer.js';

test('renders a labelled drawer and calls onClose', () => {
  const onClose = vi.fn();
  render(
    <LariDrawer title="Edit document" onClose={onClose}>
      <p>Drawer content</p>
    </LariDrawer>
  );

  expect(screen.getByText('Edit document')).toBeInTheDocument();
  expect(screen.getByText('Drawer content')).toBeInTheDocument();

  fireEvent.click(screen.getByRole('button', { name: 'Close' }));
  expect(onClose).toHaveBeenCalledTimes(1);
});
