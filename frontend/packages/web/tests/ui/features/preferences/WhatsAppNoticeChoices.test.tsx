import React from 'react';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, describe, expect, test, vi } from 'vitest';
import { WhatsAppNoticeChoices } from '../../../../dist/features/preferences/WhatsAppNoticeChoices.js';

const mocks = vi.hoisted(() => ({ apiFetch: vi.fn() }));
vi.mock('../../../../dist/app/AuthContext.js', () => ({ useAuth: () => ({ apiFetch: mocks.apiFetch }) }));
vi.mock('../../../../dist/features/admin/useCanUse.js', () => ({ useCanUse: () => () => false }));

const choices = {
  approvals: false, reviews: false, spend: false, videos: false, failures: false, digest: false,
  quietHours: false, quietStart: 22, quietEnd: 7, timeZone: 'UTC',
};

afterEach(cleanup);

describe('WhatsAppNoticeChoices', () => {
  test('saves a notice as soon as it is chosen, with no Save button', async () => {
    mocks.apiFetch.mockResolvedValue({ ok: true, status: 200, json: async () => choices });
    render(<WhatsAppNoticeChoices />);

    fireEvent.click(await screen.findByRole('switch', { name: 'Approvals waiting for you' }));

    await waitFor(() => expect(mocks.apiFetch.mock.calls.some(([, init]) => init?.method === 'PUT')).toBe(true));
    const [, init] = mocks.apiFetch.mock.calls.find(([, call]) => call?.method === 'PUT')!;
    expect(JSON.parse(init.body).approvals).toBe(true);
    expect(await screen.findByText('Your notice choices were saved.')).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Save notices' })).toBeNull();
  });
});
