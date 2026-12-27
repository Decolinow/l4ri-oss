import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { BackupApprovals } from './BackupApprovals';

afterEach(cleanup);

const item = { runId: 'r1', toolCallId: 'c1', toolName: 'open_garage', requestedByName: 'Ana' };

describe('BackupApprovals', () => {
  it('approves only with a code and a reason', async () => {
    const apiFetch = vi.fn(async (_path: string, init?: RequestInit) => new Response(JSON.stringify(init ? {} : { items: [item] })));
    render(<BackupApprovals apiFetch={apiFetch} />);
    fireEvent.click(await screen.findByRole('button', { name: 'Approve with code' }));
    const approve = screen.getByRole('button', { name: 'Approve tool call' });
    expect((approve as HTMLButtonElement).disabled).toBe(true);
    fireEvent.change(screen.getByLabelText('Code from your authenticator app'), { target: { value: '123456' } });
    fireEvent.change(screen.getByLabelText('Why are you approving this request?'), { target: { value: 'She is outside' } });
    fireEvent.click(approve);
    await waitFor(() => expect(apiFetch).toHaveBeenCalledWith(
      '/api/lari/approvals/backup/r1/c1/approve',
      expect.objectContaining({ body: JSON.stringify({ code: '123456', reason: 'She is outside' }) }),
    ));
  });

  const background = { ...item, kind: 'background', actionId: 'bg_1' };

  it('approves a background action by its own id, with a code and a reason', async () => {
    const apiFetch = vi.fn(async (_path: string, init?: RequestInit) => new Response(JSON.stringify(init ? {} : { items: [background] })));
    render(<BackupApprovals apiFetch={apiFetch} />);
    fireEvent.click(await screen.findByRole('button', { name: 'Approve with code' }));
    fireEvent.change(screen.getByLabelText('Code from your authenticator app'), { target: { value: '123456' } });
    fireEvent.change(screen.getByLabelText('Why are you approving this request?'), { target: { value: 'She is outside' } });
    fireEvent.click(screen.getByRole('button', { name: 'Approve tool call' }));
    await waitFor(() => expect(apiFetch).toHaveBeenCalledWith(
      '/api/lari/approvals/backup/background/bg_1/approve',
      expect.objectContaining({ body: JSON.stringify({ code: '123456', reason: 'She is outside' }) }),
    ));
  });

  it('denies a background action only with a reason', async () => {
    const apiFetch = vi.fn(async (_path: string, init?: RequestInit) => new Response(JSON.stringify(init ? {} : { items: [background] })));
    render(<BackupApprovals apiFetch={apiFetch} />);
    fireEvent.click(await screen.findByRole('button', { name: 'Deny' }));
    const deny = screen.getByRole('button', { name: 'Deny request' });
    expect((deny as HTMLButtonElement).disabled).toBe(true);
    fireEvent.change(screen.getByLabelText('Why are you denying? (at least 3 characters)'), { target: { value: 'Not tonight' } });
    fireEvent.click(deny);
    await waitFor(() => expect(apiFetch).toHaveBeenCalledWith(
      '/api/lari/approvals/backup/background/bg_1/reject',
      expect.objectContaining({ body: JSON.stringify({ reason: 'Not tonight' }) }),
    ));
  });

  it('shows nothing to anyone else', async () => {
    const apiFetch = vi.fn(async () => new Response(JSON.stringify({ items: [] })));
    render(<BackupApprovals apiFetch={apiFetch} />);
    await waitFor(() => expect(apiFetch).toHaveBeenCalled());
    expect(screen.queryByRole('region')).toBeNull();
  });
});
