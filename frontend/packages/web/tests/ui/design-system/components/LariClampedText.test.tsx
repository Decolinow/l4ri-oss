import React from 'react';
import { describe, expect, it } from 'vitest';
import { render } from '@testing-library/react';
import { LariClampedText } from '../../../../dist/design-system/components/LariClampedText.js';

describe('LariClampedText', () => {
  it('limits the lines and the width through custom properties and keeps the full text', () => {
    const { container } = render(<LariClampedText text="A very long description that goes on and on." lines={3} maxWidth={340} />);
    const node = container.querySelector('.lari-clamped') as HTMLElement;
    expect(node.textContent).toBe('A very long description that goes on and on.');
    expect(node.classList.contains('lari-clamped--lines-3')).toBe(true);
    expect(node.classList.contains('lari-clamped--w340')).toBe(true);
    expect(node.getAttribute('style')).toBeNull();
  });

  it('shows a dash for an empty value', () => {
    const { container } = render(<LariClampedText text="" />);
    expect(container.textContent).toBe('—');
  });
});
