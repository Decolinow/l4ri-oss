import React from 'react';
import { fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { AuthProvider } from '../../../../dist/app/AuthContext.js';
import SecurityAuditAdminPanel, { auditActionTone } from '../../../../dist/features/admin-security-audit/SecurityAuditAdminPanel.js';
import { describeAuditActor } from '../../../../dist/features/admin-security-audit/auditActor.js';
import { AuditActorCell } from '../../../../dist/features/admin-security-audit/AuditActorCell.js';
import { describeAuditDetail, isMachineId, shortenIdsInText } from '../../../../dist/features/admin-security-audit/auditDetail.js';
import { AuditDetailCell } from '../../../../dist/features/admin-security-audit/AuditDetailCell.js';

const GUID = '01a2191d-7f0e-7b25-9c3e-5d1f0a7b8c90';
const entry = (overrides: Record<string, unknown>) => ({
  id: 'e1', tenantId: 'default', userId: GUID, identifier: GUID, action: 'LoginSucceeded', detail: '', timestamp: '2026-01-01T00:00:00Z',
  ...overrides,
}) as never;

describe('describeAuditActor', () => {
  it('names the user the tenant list knows, with the login in the tooltip', () => {
    const label = describeAuditActor(entry({ action: 'LoginFailed', identifier: 'ana' }), [{ userId: GUID, displayName: 'Ana Souza' }]);
    expect(label).toMatchObject({ text: 'Ana Souza', readable: true, tooltip: 'Login ana' });
  });

  it('uses the login name of a sign-in as it is, and never prints a guid', () => {
    expect(describeAuditActor(entry({ action: 'LoginFailed', identifier: 'admin', userId: null }))).toMatchObject({ text: 'admin', readable: true });
    const unknown = describeAuditActor(entry({ action: 'MfaEnabled', identifier: GUID }));
    expect(unknown).toMatchObject({ text: expect.stringContaining('No record of who it was'), readable: false, copyValue: GUID, tooltip: 'User 01a2191d' });
  });

  it('never takes the subject of the event (a tenant, a tool call, a price) for the actor', () => {
    expect(describeAuditActor(entry({ action: 'TenantCreated', identifier: 'acme', userId: GUID }), [{ userId: GUID, displayName: 'Ana Souza' }]).text).toBe('Ana Souza');
    expect(describeAuditActor(entry({ action: 'ToolApprovalGranted', identifier: 'call_abc', userId: GUID })).text).toContain('No record of who it was');
    expect(describeAuditActor(entry({ action: 'PricingOverrideSet', identifier: 'openai/gpt-image-1', userId: null })).text).toBe('System');
  });

  it('says System for an event nobody caused', () => {
    expect(describeAuditActor(entry({ action: 'ExecutionSucceeded', userId: null, identifier: '' }))).toMatchObject({ text: 'System', readable: false });
  });

  it('never prints the text "undefined" or "null" and calls a failed sign-in with no known user Unknown', () => {
    for (const identifier of ['undefined', 'null', ' undefined ', undefined, null]) {
      const label = describeAuditActor(entry({ action: 'LoginFailed', userId: null, identifier }));
      expect(label).toMatchObject({ text: 'Unknown', readable: false });
    }
    expect(describeAuditActor(entry({ action: 'AccountLockedOut', userId: undefined, identifier: '' })).text).toBe('Unknown');
  });
});

describe('AuditActorCell', () => {
  it('offers to copy the full user id behind an unknown user', async () => {
    const writeText = vi.fn(async () => undefined);
    Object.defineProperty(navigator, 'clipboard', { value: { writeText }, configurable: true });
    render(<AuditActorCell entry={entry({ action: 'MfaEnabled', identifier: GUID })} />);

    expect(screen.getByTestId('audit-actor')).toHaveTextContent('No record of who it was');
    expect(document.body.textContent).not.toContain(GUID);
    fireEvent.click(screen.getByRole('button', { name: 'Copy the user id' }));
    await waitFor(() => expect(writeText).toHaveBeenCalledWith(GUID));
  });

  it('prints a readable actor without a copy button', () => {
    render(<AuditActorCell entry={entry({ action: 'LoginFailed', identifier: 'admin', userId: null })} />);
    expect(screen.getByTestId('audit-actor')).toHaveTextContent('admin');
    expect(screen.queryByRole('button')).toBeNull();
  });
});

describe('describeAuditDetail', () => {
  it('keeps a sentence as it is and says nothing for an empty detail', () => {
    expect(describeAuditDetail('Invalid password.')).toEqual({ kind: 'text', text: 'Invalid password.' });
    expect(describeAuditDetail('  ')).toEqual({ kind: 'empty' });
    expect(describeAuditDetail('{not json')).toEqual({ kind: 'text', text: '{not json' });
  });

  it('turns a JSON payload into readable rows and keeps the raw text apart', () => {
    const view = describeAuditDetail('{"tenantId":"acme","roles":["admin","editor"],"enabled":true,"limits":{"a":1,"b":2},"note":null}');
    expect(view.kind).toBe('fields');
    if (view.kind !== 'fields') return;
    expect(view.fields).toEqual([
      { label: 'Organization ID', value: 'acme' },
      { label: 'Roles', value: 'admin, editor' },
      { label: 'Enabled', value: 'Yes' },
      { label: 'Limits', value: '2 fields' },
    ]);
    expect(view.raw).toContain('"tenantId": "acme"');
  });
});

describe('machine ids in the audit detail', () => {
  it('recognises opaque ids and leaves words and dotted permission names alone', () => {
    expect(isMachineId('ch_01a23410d5777628a7379f3072b8ef6c')).toBe(true);
    expect(isMachineId(GUID)).toBe(true);
    expect(isMachineId('acme.reports.automation.manage')).toBe(false);
    expect(isMachineId('demo-channel')).toBe(false);
    expect(isMachineId('abcdef0123456789')).toBe(false);
  });

  it('leaves an id that names nobody to the raw payload', () => {
    const id = 'ch_01a23410d5777628a7379f3072b8ef6c';
    const { container } = render(<AuditDetailCell detail={JSON.stringify({ module: 'demo-channel', subject: id })} />);
    expect(container.querySelector('.audit-detail__fields')?.textContent).not.toContain('01a23410');
    expect(container.querySelector('.audit-detail__raw')?.textContent).toContain(id);
    expect(screen.getByText('demo-channel')).toBeInTheDocument();
  });

  it('names the person behind a user id', () => {
    render(<AuditDetailCell detail={JSON.stringify({ grantedTo: GUID })} users={[{ userId: GUID, displayName: 'Ana Souza' }]} />);
    expect(screen.getByText('Ana Souza')).toBeInTheDocument();
  });

  it('offers a break after each dot of a dotted name so a permission never splits in the middle of a word', () => {
    const permission = 'acme.reports.production.review';
    const { container } = render(<AuditDetailCell detail={JSON.stringify({ module: 'demo-channel', permission })} />);
    const value = Array.from(container.querySelectorAll('.audit-detail__row dd')).find((node) => node.textContent === permission) as HTMLElement;
    expect(value).toBeTruthy();
    expect(value.querySelectorAll('wbr')).toHaveLength(3);
    expect(value.textContent).toBe(permission);
  });
});

describe('auditActionTone', () => {
  it('is green only for an explicit success, red for failures and neutral for ordinary events', () => {
    expect(auditActionTone('LoginSucceeded')).toBe('neutral');
    expect(auditActionTone('MemorySearch')).toBe('neutral');
    expect(auditActionTone('TenantSwitched')).toBe('neutral');
    expect(auditActionTone('MfaEnabled')).toBe('success');
    expect(auditActionTone('PasswordChanged')).toBe('success');
    expect(auditActionTone('LoginFailed')).toBe('error');
    expect(auditActionTone('MfaDisabled')).toBe('warning');
  });
});

describe('security audit table', () => {
  const originalFetch = global.fetch;
  const authStatus = {
    requiresBootstrap: false,
    registrationEnabled: false,
    passwordRegistrationEnabled: true,
    googleAuthenticationEnabled: false,
    gitHubAuthenticationEnabled: false,
    googleConfigured: false,
    gitHubConfigured: false,
  };
  const row = (id: string, action: string, identifier: string, detail: string) => ({
    id, tenantId: 'default', userId: 'user-1', identifier, action, detail, timestamp: '2026-01-01T00:00:00Z',
  });

  function serve(entries: unknown[]) {
    global.fetch = vi.fn(async (input: RequestInfo | URL) => {
      const url = typeof input === 'string' ? input : input.toString();
      if (url.includes('/api/auth/status')) return { ok: true, json: async () => authStatus } as Response;
      if (url.includes('/api/admin/security-audit')) return { ok: true, json: async () => entries } as Response;
      throw new Error(`Unexpected fetch call: ${url}`);
    }) as unknown as typeof fetch;
  }

  beforeEach(() => window.history.replaceState({}, '', '/admin?showSignIns=1'));
  afterEach(() => {
    global.fetch = originalFetch;
    sessionStorage.clear();
    window.history.replaceState({}, '', '/');
    vi.restoreAllMocks();
  });

  const renderPanel = () => render(<AuthProvider><SecurityAuditAdminPanel onError={() => undefined} /></AuthProvider>);

  it('has one actor column, a neutral tag for a sign-in and a readable detail instead of JSON', async () => {
    serve([
      row('1', 'LoginSucceeded', 'ana', 'Signed in.'),
      row('2', 'MfaEnabled', 'ben', 'MFA turned on.'),
      row('3', 'LoginFailed', 'cid', 'Invalid password.'),
      row('4', 'TenantAccessChanged', 'acme', '{"tenantId":"acme","roles":["admin"],"enabled":true}'),
    ]);
    renderPanel();

    await screen.findByText('Signed in.');
    const headers = screen.getAllByRole('columnheader').map((header) => header.textContent);
    expect(headers).toEqual(['When', 'Who', 'Event', 'IP address', 'Browser', 'Detail']);
    expect(screen.queryByText('Identifier')).toBeNull();

    // A sign-in is not green; an explicit success is; a failure is red.
    expect(screen.getByText('Login succeeded').closest('.lari-status-tag')).toHaveAttribute('data-tone', 'neutral');
    expect(screen.getByText('Two-step verification turned on').closest('.lari-status-tag')).toHaveAttribute('data-tone', 'success');
    expect(screen.getByText('Login failed').closest('.lari-status-tag')).toHaveAttribute('data-tone', 'error');

    // The JSON detail is rows; the raw payload sits in a closed technical-details disclosure.
    const detail = screen.getByTestId('audit-detail-fields');
    expect(within(detail).getByText('Organization ID')).toBeInTheDocument();
    expect(within(detail).getByText('acme')).toBeInTheDocument();
    expect(within(detail).getByText('Yes')).toBeInTheDocument();
    const raw = detail.querySelector('details.lari-technical-details') as HTMLElement;
    expect(raw).not.toBeNull();
    expect(raw).not.toHaveAttribute('open');
    expect(within(raw).getByText('Raw payload')).toBeInTheDocument();
    const visible = (detail.textContent ?? '').replace(raw.textContent ?? '', '');
    expect(visible).not.toMatch(/[{}"]/);
  });

  it('puts the filters in one grid, has no label above the sign-ins switch and says the page size is a cap', async () => {
    serve(Array.from({ length: 50 }, (_, index) => row(String(index), 'LoginFailed', `user${index}`, 'Invalid password.')));
    renderPanel();

    await screen.findAllByText('Invalid password.');
    expect(document.querySelector('.lari-form-grid--columns-3')).not.toBeNull();
    // The switch is named by its own text; there is no separate "Sign-ins" field label above it.
    expect(screen.getByRole('switch', { name: 'Hide sign-ins' })).toBeInTheDocument();
    expect(screen.queryByText('Sign-ins')).toBeNull();
    // No hint under only one of the selects.
    expect(screen.queryByText(/Optional\. Leave empty/)).toBeNull();
    expect(screen.getByTestId('audit-trail-cap')).toHaveTextContent('Showing the latest 50 events.');
  });

  it('says how many events exist when the page is not full', async () => {
    serve([row('1', 'LoginFailed', 'ana', 'Invalid password.')]);
    renderPanel();

    await screen.findByText('Invalid password.');
    expect(screen.getByTestId('audit-trail-cap')).toHaveTextContent('Showing all 1 event recorded.');
  });
});

describe('opaque ids in the Detail column', () => {
  const CALL_ID = 'toolu_01AbCdEfGhIjKlMnOpQrStUv';
  const RUN_ID = '0a1b2c3d4e5f60718293a4b5c6d7e8f9';

  it('knows a provider call id (a prefix, an underscore and a long run with a digit) and leaves words alone', () => {
    expect(isMachineId(CALL_ID)).toBe(true);
    expect(isMachineId('toolu_abcdefghijklmnopqrstuvwxyz')).toBe(false);
    expect(isMachineId('acme.reports.production.review')).toBe(false);
  });

  it('cuts the ids of a sentence in the middle and keeps the whole text in the tooltip source', () => {
    const text = `Approved tool call ${CALL_ID} of run ${RUN_ID} for the weekly report.`;
    const shortened = shortenIdsInText(text);
    expect(shortened).not.toContain(CALL_ID);
    expect(shortened).not.toContain(RUN_ID);
    expect(shortened).toMatch(/^Approved tool call toolu_01AbCdEfGhI…QrStUv of run 0a1b2c3d4e5f60718…[0-9a-f]{6} for/);
    expect(shortened.endsWith(' for the weekly report.')).toBe(true);
    expect(shortenIdsInText('Signed in from a new browser.')).toBe('Signed in from a new browser.');
  });

  it('shows a sentence with shortened ids in the cell', () => {
    const { container } = render(<AuditDetailCell detail={`Approved ${CALL_ID}`} />);
    expect(container.textContent).not.toContain(CALL_ID);
    expect(container.textContent).toContain('Approved toolu_01AbCdEfGhI…QrStUv');
  });

  it('keeps a call id of a structured payload out of the rows', () => {
    const { container } = render(<AuditDetailCell detail={JSON.stringify({ toolCallId: CALL_ID, decision: 'approved' })} />);
    expect(container.querySelector('.audit-detail__fields')?.textContent).not.toContain('toolu_');
  });
});
