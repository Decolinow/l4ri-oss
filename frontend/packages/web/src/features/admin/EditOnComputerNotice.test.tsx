import React from 'react';
import { render, screen } from '@testing-library/react';
import { vi } from 'vitest';
import { EditOnComputerNotice } from './EditOnComputerNotice';

const phone = vi.hoisted(() => ({ value: false }));
vi.mock('../../hooks/useMediaQuery', () => ({ useMediaQuery: () => phone.value }));

describe('edit on a computer', () => {
  it('speaks only on a phone', () => {
    const { unmount } = render(<EditOnComputerNotice />);
    expect(screen.queryByRole('alert')).toBeNull();
    unmount();
    phone.value = true;
    render(<EditOnComputerNotice />);
    expect(screen.getByRole('alert')).toHaveTextContent('edit at length on a computer');
  });
});
