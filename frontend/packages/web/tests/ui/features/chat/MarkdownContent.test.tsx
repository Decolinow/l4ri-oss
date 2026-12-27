import React from 'react';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { expect, test, vi } from 'vitest';
import { MarkdownContent } from '../../../../dist/features/chat/MarkdownContent.js';

test('a link in an answer opens in a new tab without handing over the page', async () => {
  render(<MarkdownContent markdown="[the docs](https://example.com/docs) and [a heading](#part)" />);

  const link = await screen.findByRole('link', { name: 'the docs' });
  expect(link).toHaveAttribute('target', '_blank');
  expect(link).toHaveAttribute('rel', 'noopener noreferrer');
  expect(screen.getByRole('link', { name: 'a heading' })).not.toHaveAttribute('target');
});

test('a code block has a button that copies its code', async () => {
  const writeText = vi.fn(async () => undefined);
  Object.defineProperty(navigator, 'clipboard', { configurable: true, value: { writeText } });
  render(<MarkdownContent markdown={'```python\nprint("hi")\n```'} />);

  fireEvent.click(await screen.findByRole('button', { name: 'Copy code' }));

  await waitFor(() => expect(writeText).toHaveBeenCalledWith('print("hi")\n'));
  expect(await screen.findByText('Copied')).toBeInTheDocument();
});
