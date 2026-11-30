import React, { useState } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen } from '@testing-library/react';
import { ComposerInput } from '../../../../dist/features/chat/ComposerInput.js';

const LINE = 20; // the fallback line height used when no stylesheet is loaded

// The component adds the text area's own vertical padding to every height it sets.
const heightFor = (box: HTMLElement, rows: number) => {
  const style = window.getComputedStyle(box);
  const padding = (Number.parseFloat(style.paddingTop) || 0) + (Number.parseFloat(style.paddingBottom) || 0);
  return `${LINE * rows + padding}px`;
};

function mockScrollHeight(linesOf: (value: string) => number) {
  Object.defineProperty(HTMLTextAreaElement.prototype, 'scrollHeight', {
    configurable: true,
    get(this: HTMLTextAreaElement) {
      return linesOf(this.value) * LINE + (Number.parseFloat(window.getComputedStyle(this).paddingTop) || 0) * 2;
    },
  });
}

afterEach(() => {
  delete (HTMLTextAreaElement.prototype as { scrollHeight?: number }).scrollHeight;
});

function Harness({ onSubmit = () => {}, initial = '' }: { onSubmit?: () => void; initial?: string }) {
  const [value, setValue] = useState(initial);
  return <ComposerInput aria-label="Message" value={value} onValueChange={setValue} onSubmit={onSubmit} />;
}

describe('ComposerInput', () => {
  it('starts at two rows and grows with its text up to ten rows, then scrolls', () => {
    mockScrollHeight((value) => value.split('\n').length);
    render(<Harness />);
    const box = screen.getByRole('textbox', { name: 'Message' }) as HTMLTextAreaElement;
    expect(box.style.height).toBe(heightFor(box, 2));

    fireEvent.change(box, { target: { value: 'a\nb\nc\nd\ne' } });
    expect(box.style.height).toBe(heightFor(box, 5));
    expect(box.style.overflowY).toBe('hidden');

    fireEvent.change(box, { target: { value: Array.from({ length: 30 }, (_, index) => `row ${index}`).join('\n') } });
    expect(box.style.height).toBe(heightFor(box, 10));
    expect(box.style.overflowY).toBe('auto');

    fireEvent.change(box, { target: { value: '' } });
    expect(box.style.height).toBe(heightFor(box, 2));
  });

  it('does not measure a very large paste on every change', () => {
    const measured = vi.fn(() => 5);
    mockScrollHeight(measured);
    render(<Harness />);
    const box = screen.getByRole('textbox', { name: 'Message' }) as HTMLTextAreaElement;
    measured.mockClear();

    fireEvent.change(box, { target: { value: 'x'.repeat(1_000_000) } });

    expect(measured).not.toHaveBeenCalled();
    expect(box.style.height).toBe(heightFor(box, 10));
    expect(box.value).toHaveLength(1_000_000);
  });

  it('keeps a pasted 1,000,000-character text whole: there is no maxlength', () => {
    render(<Harness />);
    const box = screen.getByRole('textbox', { name: 'Message' });
    expect(box).not.toHaveAttribute('maxlength');
    fireEvent.change(box, { target: { value: 'y'.repeat(1_000_000) } });
    expect((box as HTMLTextAreaElement).value).toHaveLength(1_000_000);
  });

  it('sends on Enter, inserts a line break on Shift+Enter and never sends while composing', () => {
    const onSubmit = vi.fn();
    render(<Harness onSubmit={onSubmit} initial="hello" />);
    const box = screen.getByRole('textbox', { name: 'Message' });

    expect(fireEvent.keyDown(box, { key: 'Enter', shiftKey: true })).toBe(true); // not prevented: the browser adds the break
    expect(onSubmit).not.toHaveBeenCalled();

    fireEvent.keyDown(box, { key: 'Enter', keyCode: 229 });
    fireEvent.compositionStart(box);
    fireEvent.keyDown(box, { key: 'Enter' });
    fireEvent.compositionEnd(box);
    expect(onSubmit).not.toHaveBeenCalled();

    expect(fireEvent.keyDown(box, { key: 'Enter' })).toBe(false); // prevented: no stray line break either
    expect(onSubmit).toHaveBeenCalledTimes(1);
  });

  it('lets the caller handle a key first', () => {
    const onSubmit = vi.fn();
    render(
      <ComposerInput
        aria-label="Message"
        value=""
        onValueChange={() => {}}
        onSubmit={onSubmit}
        onKeyDown={(event) => event.preventDefault()}
      />,
    );
    fireEvent.keyDown(screen.getByRole('textbox', { name: 'Message' }), { key: 'Enter' });
    expect(onSubmit).not.toHaveBeenCalled();
  });
});
