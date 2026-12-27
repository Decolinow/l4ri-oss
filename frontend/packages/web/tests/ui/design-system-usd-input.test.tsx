import React from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen } from '@testing-library/react';
import { LariUsdInput } from '../../dist/design-system/components/LariUsdInput.js';
import { setUsdToBrlRate } from '../../dist/utils/reais.js';

afterEach(() => setUsdToBrlRate(null));

describe('a field of AI spend', () => {
  it('shows reais and hands back dollars when there is a rate', () => {
    setUsdToBrlRate(5);
    const change = vi.fn();
    render(<LariUsdInput aria-label="limit" value={10} onChange={change} />);
    expect(screen.getByRole('spinbutton')).toHaveValue('50');

    fireEvent.change(screen.getByRole('spinbutton'), { target: { value: '12' } });

    expect(change).toHaveBeenLastCalledWith(2.4);
  });

  it('takes dollars when there is no rate', () => {
    render(<LariUsdInput aria-label="limit" value={10} onChange={() => undefined} />);

    expect(screen.getByRole('spinbutton')).toHaveValue('10');
    expect(screen.getByText('US$')).toBeInTheDocument();
  });
});
