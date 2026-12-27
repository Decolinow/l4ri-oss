import { expect, test, vi } from 'vitest';
import { fireEvent, render, screen } from '@testing-library/react';
import { LariPageSkeleton } from '../../../../dist/design-system/components/LariPageSkeleton.js';
import { LariLoadMoreButton } from '../../../../dist/design-system/components/LariLoadMoreButton.js';
import { LariNotFoundState } from '../../../../dist/design-system/components/LariNotFoundState.js';
import { LariEmptyState } from '../../../../dist/design-system/components/LariEmptyState.js';
import { LariErrorState } from '../../../../dist/design-system/components/LariErrorState.js';

test('the page skeleton names its busy region from the first frame', () => {
  render(<LariPageSkeleton label="Loading campaigns" card />);
  const region = screen.getByRole('status', { name: 'Loading campaigns' });
  expect(region).toHaveAttribute('aria-busy', 'true');
  expect(region).toHaveClass('lari-page-skeleton--card');
});

test('the load-more button shows only while a cursor remains', () => {
  const onClick = vi.fn();
  const { rerender } = render(<LariLoadMoreButton cursor={null} loading={false} onClick={onClick} />);
  expect(screen.queryByRole('button')).toBeNull();
  rerender(<LariLoadMoreButton cursor="abc" loading={false} onClick={onClick} />);
  fireEvent.click(screen.getByRole('button', { name: 'Load more' }));
  expect(onClick).toHaveBeenCalledTimes(1);
});

test('the not-found state takes focus, says what is missing and offers the way back', () => {
  const onBack = vi.fn();
  render(<LariNotFoundState what="content piece" backLabel="Back to content" onBack={onBack} />);
  expect(screen.getByTestId('not-found-state')).toHaveFocus();
  expect(screen.getByText('This content piece does not exist or is no longer available.')).toBeInTheDocument();
  expect(screen.queryByRole('button', { name: 'Retry' })).toBeNull();
  fireEvent.click(screen.getByRole('button', { name: 'Back to content' }));
  expect(onBack).toHaveBeenCalledTimes(1);
});

test('the empty state takes up to two actions and makes the first one primary', () => {
  const first = vi.fn();
  const second = vi.fn();
  render(
    <LariEmptyState
      title="No campaigns yet"
      description="A campaign groups posts."
      actions={[{ label: 'New campaign', onClick: first }, { label: 'Import', onClick: second }, { label: 'Third', onClick: vi.fn() }]}
    />,
  );
  expect(screen.getAllByRole('button')).toHaveLength(2);
  expect(screen.getByRole('button', { name: 'New campaign' })).toHaveClass('ant-btn-primary');
  expect(screen.getByRole('button', { name: 'Import' })).not.toHaveClass('ant-btn-primary');
  fireEvent.click(screen.getByRole('button', { name: 'Import' }));
  expect(second).toHaveBeenCalledTimes(1);
});

test('the error state can warn, describe and leave out Retry', () => {
  const { rerender } = render(<LariErrorState variant="compact" message="Not allowed." severity="warning" description="Ask an owner." />);
  expect(screen.getByRole('alert')).toHaveTextContent('Not allowed.');
  expect(screen.getByRole('alert')).toHaveTextContent('Ask an owner.');
  expect(screen.getByRole('alert')).toHaveClass('lari-alert--warning');
  expect(screen.queryByRole('button', { name: 'Retry' })).toBeNull();
  rerender(<LariErrorState variant="compact" message="Could not load." retry={() => undefined} />);
  expect(screen.getByRole('alert')).toHaveClass('lari-alert--error');
  expect(screen.getByRole('button', { name: 'Retry' })).toBeInTheDocument();
});
