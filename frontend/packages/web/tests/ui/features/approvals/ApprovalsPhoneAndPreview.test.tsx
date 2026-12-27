import React from 'react';
import { afterEach, describe, expect, test, vi } from 'vitest';
import { fireEvent, render, screen, within } from '@testing-library/react';
import { clickRowAction } from '../../rowActionHelper';
import { ApprovalsPage } from '../../../../dist/features/approvals/ApprovalsPage.js';
import { registerToolPreview } from '../../../../dist/features/approvals/toolPreview.js';

vi.setConfig({ testTimeout: 60000 });

const mockApi = vi.hoisted(() => ({ apiFetch: vi.fn() }));

vi.mock('../../../../dist/app/AuthContext.js', () => ({
  useAuth: () => ({ apiFetch: mockApi.apiFetch, profile: { roles: [] } }),
}));

const calls = Array.from({ length: 7 }, (_, index) => ({
  runId: `run-${index}`, sessionId: 's', agentId: 'a', agentName: 'Agent', toolCallId: `call-${index}`, toolName: 'publish_post',
  risk: 'Write', kind: 'tool', argumentsSummary: 'assetId=x', arguments: { assetId: 'x' }, requestedBy: 'u',
  requestedAt: '2026-11-25T10:00:00Z', expiresAt: null, requiresPrivilege: false, canApprove: true,
}));

function serve(items: typeof calls = calls) {
  mockApi.apiFetch.mockImplementation(async (url: string) => {
    const payload = url.includes('/approvals/pending') ? { items, total: items.length }
      : url.includes('/background') ? { items: [], hasMore: false } : { items: [], total: 0 };
    return { ok: true, status: 200, headers: new Headers(), json: async () => payload } as unknown as Response;
  });
}

const phone = () => vi.stubGlobal('matchMedia', (query: string) => ({ matches: query.includes('640px'), media: query, addEventListener() {}, removeEventListener() {}, addListener() {}, removeListener() {} }));

afterEach(() => { registerToolPreview(null); vi.unstubAllGlobals(); });

describe('approvals on a phone and with media', () => {
  test('the filters fold behind one button', async () => {
    phone();
    serve();
    render(<ApprovalsPage onOpenRun={() => {}} />);

    const button = await screen.findByRole('button', { name: 'Filters' });
    expect(screen.queryByLabelText('Filter by agent')).toBeNull();
    fireEvent.click(button);
    expect(screen.getAllByLabelText('Filter by agent').length).toBeGreaterThan(0);
  });

  test('the host draws the media of a call before it is approved', async () => {
    serve(calls.slice(0, 1));
    registerToolPreview(({ arguments: args }) => <img alt={`Asset ${String(args.assetId)}`} />);
    render(<ApprovalsPage onOpenRun={() => {}} />);

    await screen.findAllByText('Agent');
    await clickRowAction('Review', 'Publish post');
    const dialog = await screen.findByRole('dialog');
    expect(within(dialog).getByRole('img', { name: 'Asset x' })).toBeTruthy();
    expect(within(dialog).getByRole('button', { name: 'Approve this request' })).toBeTruthy();
  });
});
