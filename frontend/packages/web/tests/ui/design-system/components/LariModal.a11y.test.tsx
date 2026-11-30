import { expect, test } from 'vitest';
import React from 'react';
import { fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { vi } from 'vitest';
import { AdminModalErrorProvider, LariModal } from '../../../../dist/design-system/components/LariModal.js';

test('exposes a labelled dialog with a reachable close action', () => {
  render(
    <LariModal title="Edit settings" onClose={() => undefined}>
      <button type="button">Save</button>
    </LariModal>
  );

  const dialog = screen.getByRole('dialog', { name: 'Edit settings' });
  expect(dialog).toBeInTheDocument();
  expect(screen.getByRole('button', { name: 'Close' })).toBeInTheDocument();
});

test('renders the page error inside the open form modal', () => {
  render(
    <AdminModalErrorProvider error="The record already exists." onClear={() => undefined}>
      <LariModal title="New record" onClose={() => undefined}>
        <button type="button">Save</button>
      </LariModal>
    </AdminModalErrorProvider>
  );

  const dialog = screen.getByRole('dialog', { name: 'New record' });
  expect(within(dialog).getByRole('alert')).toHaveTextContent('The record already exists.');
  expect(screen.getAllByRole('alert')).toHaveLength(1);
});

test('closing a modal with nothing typed does not ask for confirmation', () => {
  const onClose = vi.fn();
  render(
    <LariModal title="New record" onClose={onClose}>
      <input aria-label="Name" />
    </LariModal>
  );

  fireEvent.click(screen.getByRole('button', { name: 'Close' }));
  expect(onClose).toHaveBeenCalledTimes(1);
});

test('closing a modal after typing asks before discarding, and keeping the edit leaves it open', async () => {
  const onClose = vi.fn();
  render(
    <LariModal title="New record" onClose={onClose}>
      <input aria-label="Name" />
    </LariModal>
  );

  fireEvent.change(screen.getByLabelText('Name'), { target: { value: 'Northwind' } });
  fireEvent.click(screen.getByRole('button', { name: 'Close' }));

  expect((await screen.findAllByText('Discard changes?')).length).toBeGreaterThan(0);
  expect(onClose).not.toHaveBeenCalled();
  fireEvent.click(screen.getByRole('button', { name: 'Keep editing' }));
  await waitFor(() => expect(screen.queryByText('Discard changes?')).not.toBeInTheDocument());
  expect(onClose).not.toHaveBeenCalled();

  fireEvent.click(screen.getByRole('button', { name: 'Close' }));
  fireEvent.click(await screen.findByRole('button', { name: 'Discard changes' }));
  await waitFor(() => expect(onClose).toHaveBeenCalledTimes(1));
});
