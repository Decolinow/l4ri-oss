import React from 'react';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, test, vi } from 'vitest';
import { TwoFactorSection } from '../../../../dist/features/account-security/TwoFactorSection.js';
import { LariThemeProvider } from '../../../../dist/design-system/theme/LariThemeProvider.js';

const mocks = vi.hoisted(() => ({
  apiFetch: vi.fn(),
  refreshProfile: vi.fn(async () => undefined),
  profile: {} as Record<string, unknown>,
}));

vi.mock('../../../../dist/app/AuthContext.js', () => ({
  useAuth: () => ({ profile: mocks.profile, apiFetch: mocks.apiFetch, refreshProfile: mocks.refreshProfile }),
}));

const reply = (status: number, body?: unknown) =>
  ({ ok: status >= 200 && status < 300, status, json: async () => body ?? {} }) as Response;

const renderSection = (onDone?: () => void) =>
  render(<LariThemeProvider><TwoFactorSection onDone={onDone} /></LariThemeProvider>);

beforeEach(() => {
  mocks.apiFetch.mockReset();
  mocks.refreshProfile.mockClear();
  mocks.profile = { authenticationProviders: ['Password'], mfaEnabled: false, mfaRequired: false };
});

afterEach(cleanup);

describe('TwoFactorSection', () => {
  test('enrolls with a local QR code and the typed key, then shows the recovery codes once', async () => {
    mocks.apiFetch.mockImplementation(async (path: string) => path.endsWith('/confirm')
      ? reply(200, { recoveryCodes: ['aaaa-1111', 'bbbb-2222'] })
      : reply(200, { secret: 'ABCDEFGHIJKL', otpAuthUri: 'otpauth://totp/Lari:ana?secret=ABCDEFGHIJKL' }));
    const onDone = vi.fn();
    renderSection(onDone);

    fireEvent.click(screen.getByRole('button', { name: 'Set up two-step verification' }));
    expect(await screen.findByText('ABCD EFGH IJKL')).toBeInTheDocument();
    expect(screen.getByRole('img', { name: 'QR code for the authenticator app' }).querySelector('svg')).not.toBeNull();
    fireEvent.change(screen.getByLabelText(/Code from the app/), { target: { value: '123456' } });
    fireEvent.click(screen.getByRole('button', { name: 'Confirm' }));

    expect(await screen.findByText('aaaa-1111')).toBeInTheDocument();
    expect(mocks.apiFetch).toHaveBeenLastCalledWith('/api/auth/mfa/enroll/confirm', expect.objectContaining({ body: '{"code":"123456"}' }));
    fireEvent.click(screen.getByRole('button', { name: 'I saved the codes' }));
    await waitFor(() => expect(onDone).toHaveBeenCalled());
    expect(mocks.refreshProfile).toHaveBeenCalled();
  });

  test('turns it off with a current code', async () => {
    mocks.profile = { authenticationProviders: ['Password'], mfaEnabled: true, mfaRequired: false };
    mocks.apiFetch.mockResolvedValue(reply(204));
    renderSection();

    fireEvent.click(screen.getByRole('button', { name: 'Turn off two-step verification' }));
    fireEvent.change(screen.getByLabelText(/Current code/), { target: { value: '654321' } });
    fireEvent.click(screen.getByRole('button', { name: 'Turn off' }));

    await waitFor(() => expect(mocks.refreshProfile).toHaveBeenCalled());
    expect(mocks.apiFetch).toHaveBeenCalledWith('/api/auth/mfa/disable', expect.objectContaining({ body: '{"code":"654321"}' }));
  });

  test('moves to another phone with a recovery code, even when the account must keep it', async () => {
    mocks.profile = { authenticationProviders: ['Password'], mfaEnabled: true, mfaRequired: true };
    mocks.apiFetch.mockResolvedValue(reply(200, { secret: 'MNOPQRSTUVWX', otpAuthUri: 'otpauth://totp/Lari:ana?secret=MNOPQRSTUVWX' }));
    renderSection();

    fireEvent.click(screen.getByRole('button', { name: 'Set up on another phone' }));
    const field = screen.getByLabelText(/Current code/);
    expect(field).toHaveAttribute('inputmode', 'text');
    fireEvent.change(field, { target: { value: 'AAAA1111-BBBB2222' } });
    fireEvent.click(screen.getByRole('button', { name: 'Confirm' }));

    expect(await screen.findByText('MNOP QRST UVWX')).toBeInTheDocument();
    expect(mocks.apiFetch).toHaveBeenCalledWith('/api/auth/mfa/replace', expect.objectContaining({ body: '{"code":"AAAA1111-BBBB2222"}' }));
  });

  test('offers no way to turn it off when the account must keep it', () => {
    mocks.profile = { authenticationProviders: ['Password'], mfaEnabled: true, mfaRequired: true };
    renderSection();

    expect(screen.getByText('Administrator accounts cannot turn it off.')).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: /Turn off/ })).toBeNull();
  });
});
