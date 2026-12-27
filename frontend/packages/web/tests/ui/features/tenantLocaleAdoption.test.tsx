import React from 'react';
import { render, screen } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { AuthProvider } from '../../../dist/app/AuthContext.js';
import { LariLocaleProvider } from '../../../dist/design-system/theme/LariLocaleProvider.js';
import { RagChunkPreview } from '../../../dist/features/admin-rag/RagChunkPreview.js';
import BudgetProgressPanel from '../../../dist/features/admin-budgets/BudgetProgressPanel.js';
import SecurityAuditAdminPanel from '../../../dist/features/admin-security-audit/SecurityAuditAdminPanel.js';

const plain = (value: string | null) => (value ?? '').replace(/[  ]/g, ' ');

const preview = {
  previewId: 'p1',
  tenantId: 'default',
  fileName: 'guide.pdf',
  contentType: 'application/pdf',
  fileSizeBytes: 2048,
  extractedCharacterCount: 12345,
  estimatedTokenCount: 3000,
  contentTruncated: false,
  chunkCount: 0,
  chunks: [],
  suggestions: { tags: [], description: '' },
  warnings: [],
  expiresAt: '2026-01-01T00:00:00Z',
};

// The Administration screens write numbers, money and dates in one pattern whatever the tenant locale (the tenant time zone still
// decides the day and the hour), so a screen of them never disagrees with the one beside it.
describe('Administration screens and the tenant locale', () => {
  const originalFetch = global.fetch;

  afterEach(() => {
    global.fetch = originalFetch;
    sessionStorage.clear();
    vi.restoreAllMocks();
  });

  it('formats document counts in the Administration pattern with any provider locale', () => {
    const { unmount } = render(
      <RagChunkPreview preview={preview as never} status="ready" error={null} onRetry={() => undefined} />,
    );
    expect(screen.getByText('12,345')).toBeInTheDocument();
    unmount();

    render(
      <LariLocaleProvider locale="pt-BR">
        <RagChunkPreview preview={preview as never} status="ready" error={null} onRetry={() => undefined} />
      </LariLocaleProvider>,
    );
    expect(screen.getByText('12,345')).toBeInTheDocument();
  });

  it('formats budget money in the Administration pattern with any provider locale', async () => {
    global.fetch = vi.fn(async (input: RequestInfo | URL) => {
      const url = typeof input === 'string' ? input : input.toString();
      const body = url.includes('/api/auth/status')
        ? { requiresBootstrap: false, registrationEnabled: false, passwordRegistrationEnabled: true }
        : {
          generatedAtUtc: '2026-08-04T12:00:00Z',
          budgets: [{
            budgetId: 'b1', scope: 'Tenant', userId: null, agentId: null, limitType: 'Currency',
            limit: 1234.5, currentSpend: 10, remaining: 1224.5, usagePercentage: 0.01, period: 'Monthly',
            periodLabel: 'Monthly', isBreached: false, isApproaching: false, currency: 'BRL',
          }],
        };
      return { ok: true, json: async () => body } as Response;
    }) as unknown as typeof fetch;

    render(
      <LariLocaleProvider locale="pt-BR">
        <AuthProvider>
          <BudgetProgressPanel agents={[]} onError={() => undefined} />
        </AuthProvider>
      </LariLocaleProvider>,
    );

    expect(await screen.findByText((text) => plain(text).includes('R$ 1,224.50 remaining'))).toBeInTheDocument();
  });

  it('shows audit timestamps in the tenant time zone and written in the Regional locale', async () => {
    global.fetch = vi.fn(async (input: RequestInfo | URL) => {
      const url = typeof input === 'string' ? input : input.toString();
      const body = url.includes('/api/admin/security-audit')
        ? [{
          id: 'entry-1', tenantId: 'default', userId: 'user-1', identifier: 'admin',
          action: 'LoginFailed', detail: 'Invalid password.', timestamp: '2026-01-01T00:00:00Z',
        }]
        : { requiresBootstrap: false, registrationEnabled: false, passwordRegistrationEnabled: true };
      return { ok: true, json: async () => body } as Response;
    }) as unknown as typeof fetch;

    const { unmount } = render(
      <AuthProvider><SecurityAuditAdminPanel onError={() => undefined} /></AuthProvider>,
    );
    // The cell shows the date and the time on two lines; the title holds the whole instant.
    expect(await screen.findByText((text) => plain(text) === 'Jan 1, 2026')).toBeInTheDocument();
    expect(screen.getByText((text) => plain(text) === '00:00')).toBeInTheDocument();
    unmount();

    render(
      <LariLocaleProvider locale="pt-BR" timeZone="America/Sao_Paulo">
        <AuthProvider><SecurityAuditAdminPanel onError={() => undefined} /></AuthProvider>
      </LariLocaleProvider>,
    );
    expect(await screen.findByText((text) => /^31 de dez\.? de 2025$/.test(plain(text)))).toBeInTheDocument();
    expect(screen.getByText('21:00')).toBeInTheDocument();
  });
});
