import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { describe, expect, it, vi } from 'vitest';
import { MyMemoriesCard } from '../../../../dist/features/preferences/MyMemoriesCard.js';

describe('MyMemoriesCard', () => {
  it('asks for the export of the signed-in user and says when it fails', async () => {
    const apiFetch = vi.fn(async (url: string) => (url.endsWith('/export')
      ? new Response('', { status: 500 })
      : new Response('[]', { status: 200 })));
    render(<MyMemoriesCard apiFetch={apiFetch} />);

    fireEvent.click(screen.getByRole('button', { name: 'Export my memories' }));

    await waitFor(() => expect(screen.getByRole('alert')).toBeTruthy());
    expect(apiFetch).toHaveBeenCalledWith('/api/lari/memories/export');
  });

  it('lists what is remembered, deletes one item and pauses the memory', async () => {
    const calls: string[] = [];
    const apiFetch = vi.fn(async (url: string, init?: RequestInit) => {
      calls.push(`${init?.method ?? 'GET'} ${url}`);
      if (url === '/api/lari/memories') {
        return new Response(JSON.stringify([{ id: 'm1', excerpt: 'Likes short answers', createdAt: '2026-12-01T10:00:00Z' }]));
      }
      return new Response(JSON.stringify({ paused: false }));
    });
    render(<MyMemoriesCard apiFetch={apiFetch} />);

    fireEvent.click(await screen.findByRole('switch', { name: 'Pause memory' }));
    await waitFor(() => expect(calls).toContain('PUT /api/lari/memories/choices'));

    fireEvent.click(screen.getByRole('button', { name: 'Delete memory: Likes short answers' }));
    fireEvent.click(await screen.findByRole('button', { name: 'Delete' }));
    await waitFor(() => expect(screen.queryByText('Likes short answers')).toBeNull());
    expect(calls).toContain('DELETE /api/lari/memories/m1');
  });
});
