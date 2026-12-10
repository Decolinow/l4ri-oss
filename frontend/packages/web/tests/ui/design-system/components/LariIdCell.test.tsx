import React from 'react';
import { describe, expect, it } from 'vitest';
import { render, screen } from '@testing-library/react';
import { LariIdCell, shortenId } from '../../../../dist/design-system/components/LariIdCell.js';

describe('shortenId', () => {
  it('keeps a short id as it is', () => {
    expect(shortenId('ch_01abc', 24)).toBe('ch_01abc');
  });

  it('keeps the head and the tail of a long id around an ellipsis, within the limit', () => {
    const shortened = shortenId('prod_01a23185ab727b699b34b0cdccf545fe', 24);
    expect(shortened.length).toBeLessThanOrEqual(24);
    expect(shortened.startsWith('prod_01a2')).toBe(true);
    expect(shortened.endsWith('45fe')).toBe(true);
    expect(shortened).toContain('…');
  });
});

describe('LariIdCell', () => {
  it('prints the shortened id in one monospace token and copies the full value', () => {
    const full = 'prod_01a23185ab727b699b34b0cdccf545fe';
    const { container } = render(<LariIdCell value={full} label="production id" />);
    const code = container.querySelector('code.lari-copy-chip__value') as HTMLElement;
    expect(code.textContent).not.toBe(full);
    expect(code.textContent).toContain('…');
    expect(screen.getByRole('button', { name: 'Copy production id' })).toBeInTheDocument();
  });

  it('shows a dash when there is no id', () => {
    const { container } = render(<LariIdCell value={undefined} label="channel id" />);
    expect(container.textContent).toBe('-');
  });
});
