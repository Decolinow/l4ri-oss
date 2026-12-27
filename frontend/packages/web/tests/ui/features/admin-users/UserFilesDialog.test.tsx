import React from 'react';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, test, vi } from 'vitest';
import { UserFilesDialog } from '../../../../dist/features/admin-users/UserFilesDialog.js';

const mocks = vi.hoisted(() => ({ apiFetch: vi.fn() }));

vi.mock('../../../../dist/app/AuthContext.js', () => ({ useAuth: () => ({ apiFetch: mocks.apiFetch }) }));

const reply = (status: number, body?: unknown) =>
  ({ ok: status >= 200 && status < 300, status, headers: new Headers(), json: async () => body ?? {} }) as Response;

const file = (mediaId: string, state: string) => ({
  mediaId, contentType: 'image/png', sizeBytes: 2048, state,
  createdAt: '2026-12-20T10:00:00Z', expiresAt: '2027-01-20T10:00:00Z',
});

beforeEach(() => mocks.apiFetch.mockReset());
afterEach(cleanup);

const open = () => render(<UserFilesDialog userId="user-1" name="Ana" onClose={() => undefined} />);

describe('UserFilesDialog', () => {
  test('lists the files without offering the content and deletes one after the confirmation', async () => {
    mocks.apiFetch.mockImplementation(async (_path: string, init?: RequestInit) => init?.method === 'DELETE'
      ? reply(204)
      : reply(200, [file('m1', 'available'), file('m2', 'deleted')]));
    open();

    const button = await screen.findByRole('button', { name: /^Delete: Image/ });
    expect(screen.getAllByRole('button', { name: /^Delete: / })).toHaveLength(1);
    expect(screen.queryByRole('link')).toBeNull();
    expect(screen.queryByRole('button', { name: /download/i })).toBeNull();
    fireEvent.click(button);
    expect(mocks.apiFetch.mock.calls.some(([, init]) => init?.method === 'DELETE')).toBe(false);
    fireEvent.click(await screen.findByRole('button', { name: 'Delete' }));

    expect(await screen.findByText('The file was deleted.')).toBeTruthy();
    expect(mocks.apiFetch).toHaveBeenCalledWith('/api/admin/media/m1?userId=user-1', { method: 'DELETE' });
  });

  test('explains a server that keeps no files per person', async () => {
    mocks.apiFetch.mockResolvedValue(reply(404));
    open();
    expect(await screen.findByText('This server does not keep files per person.')).toBeTruthy();
  });

  test('says when a person has no files', async () => {
    mocks.apiFetch.mockResolvedValue(reply(200, []));
    open();
    expect(await screen.findByText('This person has no files.')).toBeTruthy();
  });
});
