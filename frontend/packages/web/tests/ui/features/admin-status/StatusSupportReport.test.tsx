import React from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { AuthProvider } from '../../../../dist/app/AuthContext.js';
import { SupportReportButton } from '../../../../dist/features/admin-status/SupportReportButton.js';

const REPORT = '# System status report\n\nBuild: 1.2.3\n';

function response(body: string, status = 200) {
  return { ok: status < 300, status, headers: new Headers(), text: async () => body, json: async () => ({}) } as Response;
}

describe('SupportReportButton', () => {
  const originalFetch = global.fetch;
  const originalClipboard = Object.getOwnPropertyDescriptor(navigator, 'clipboard');

  afterEach(() => {
    global.fetch = originalFetch;
    if (originalClipboard) Object.defineProperty(navigator, 'clipboard', originalClipboard);
    else Reflect.deleteProperty(navigator, 'clipboard');
    sessionStorage.clear();
    vi.restoreAllMocks();
  });

  function setup(reportStatus = 200) {
    const calls: Array<{ url: string; accept: string | null }> = [];
    global.fetch = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = typeof input === 'string' ? input : input.toString();
      if (url.includes('/api/auth/status')) return { ok: true, status: 200, headers: new Headers(), json: async () => ({ requiresBootstrap: false, registrationEnabled: false }) } as Response;
      calls.push({ url, accept: new Headers(init?.headers).get('Accept') });
      return response(REPORT, reportStatus);
    }) as unknown as typeof fetch;
    return calls;
  }

  function clipboard(writeText: (text: string) => Promise<void>) {
    Object.defineProperty(navigator, 'clipboard', { configurable: true, value: { writeText } });
  }

  it('copies the report text', async () => {
    const calls = setup();
    const writeText = vi.fn(async () => undefined);
    clipboard(writeText);
    render(<AuthProvider><SupportReportButton /></AuthProvider>);

    fireEvent.click(await screen.findByRole('button', { name: /Copy support report/ }));

    await waitFor(() => expect(writeText).toHaveBeenCalledWith(REPORT));
    expect(await screen.findByRole('button', { name: /Copied/ })).toBeInTheDocument();
    expect(calls).toHaveLength(1);
    expect(calls[0].url).toContain('/api/admin/system/status/support-report');
    expect(calls[0].accept).toBe('text/markdown');
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
  });

  it('falls back to a textarea when the clipboard is refused', async () => {
    setup();
    clipboard(async () => { throw new DOMException('denied', 'NotAllowedError'); });
    render(<AuthProvider><SupportReportButton /></AuthProvider>);

    fireEvent.click(await screen.findByRole('button', { name: /Copy support report/ }));

    const box = await screen.findByLabelText('Copyable status text');
    expect(box).toHaveValue(REPORT);
    expect(box).toHaveAttribute('readonly');
    expect(screen.getByText(/did not allow copying/)).toBeInTheDocument();
  });

  it('falls back to the textarea when the browser has no clipboard at all', async () => {
    setup();
    Reflect.deleteProperty(navigator, 'clipboard');
    render(<AuthProvider><SupportReportButton /></AuthProvider>);

    fireEvent.click(await screen.findByRole('button', { name: /Copy support report/ }));

    expect(await screen.findByLabelText('Copyable status text')).toHaveValue(REPORT);
  });

  it('says so when the report cannot be built', async () => {
    setup(503);
    const writeText = vi.fn(async () => undefined);
    clipboard(writeText);
    render(<AuthProvider><SupportReportButton /></AuthProvider>);

    fireEvent.click(await screen.findByRole('button', { name: /Copy support report/ }));

    expect(await screen.findByText(/could not be built \(request failed with 503\)/)).toBeInTheDocument();
    expect(writeText).not.toHaveBeenCalled();
  });
});
