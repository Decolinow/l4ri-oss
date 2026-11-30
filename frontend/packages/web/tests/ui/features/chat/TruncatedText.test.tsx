import React from 'react';
import { fireEvent, render, screen } from '@testing-library/react';
import { describe, expect, it } from 'vitest';
import { TruncatedText } from '../../../../dist/features/chat/TruncatedText.js';

const measure = (scrollWidth: number, clientWidth: number) => {
  Object.defineProperty(HTMLElement.prototype, 'scrollWidth', { configurable: true, get: () => scrollWidth });
  Object.defineProperty(HTMLElement.prototype, 'clientWidth', { configurable: true, get: () => clientWidth });
};

describe('TruncatedText', () => {
  it('opens the full text as a tooltip only when the line is cut', async () => {
    measure(300, 120);
    render(<TruncatedText text="A very long conversation title about quarterly planning" />);
    fireEvent.mouseEnter(screen.getByText('A very long conversation title about quarterly planning'));
    expect(await screen.findByRole('tooltip')).toHaveTextContent('A very long conversation title about quarterly planning');
  });

  it('adds no tooltip when the text fits', async () => {
    measure(100, 120);
    render(<TruncatedText text="Short title" />);
    fireEvent.mouseEnter(screen.getByText('Short title'));
    await new Promise((resolve) => setTimeout(resolve, 600));
    expect(screen.queryByRole('tooltip')).toBeNull();
  });
});
