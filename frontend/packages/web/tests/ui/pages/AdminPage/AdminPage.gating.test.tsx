import React from 'react';
import { render, screen, waitFor } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { AuthProvider, useAuth } from '../../../../dist/app/AuthContext.js';
import AdminPage from '../../../../dist/pages/AdminPage/AdminPage.js';

vi.setConfig({ testTimeout: 60000 });

/** The shell mounts the console once the session is known; the test does the same. */
function SignedIn({ children }: { children: React.ReactNode }) {
  const { profile, isLoading } = useAuth();
  return !isLoading && profile ? <>{children}</> : null;
}

const page = () => <AuthProvider><SignedIn><AdminPage onBack={() => undefined} /></SignedIn></AuthProvider>;

function json(body: unknown, status = 200) {
  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });
}

function profileWith(roles: string[], permissions: string[]) {
  return {
    userId: 'u1', tenantId: 'default', userName: 'person', email: 'p@example.com', displayName: 'Person',
    roles, permissions, authenticationProviders: ['Password'], isActive: true,
    createdAt: '2026-01-01T00:00:00Z', updatedAt: '2026-01-01T00:00:00Z',
  };
}

/** Signs in with the given access and records every request the console makes. */
function signInAs(roles: string[], permissions: string[]) {
  sessionStorage.setItem('lari.access_token', 'token');
  sessionStorage.setItem('lari.tenant', 'default');
  const requested: string[] = [];
  vi.spyOn(global, 'fetch').mockImplementation(async (input, init) => {
    const url = String(input).replace(/^https?:\/\/[^/]+/, '');
    requested.push(`${init?.method ?? 'GET'} ${url}`);
    if (url.includes('/api/auth/status')) {
      return json({
        requiresBootstrap: false, tenantMode: 'SingleTenant', registrationEnabled: false, passwordRegistrationEnabled: true,
        googleAuthenticationEnabled: false, gitHubAuthenticationEnabled: false, googleConfigured: false, gitHubConfigured: false,
      });
    }
    if (url.includes('/api/auth/me')) return json(profileWith(roles, permissions));
    if (url.includes('/api/auth/tenants')) return json([]);
    if (url.includes('/api/admin/access-profiles')) return json({ items: [], limits: { maxProfiles: 100, maxPerUser: 10 } });
    if (url.includes('/api/admin/permissions')) return json({ areas: [], hostLevel: [] });
    if (url.includes('/api/admin/security-audit')) return json([]);
    if (url.includes('/api/admin/settings')) return json({ tenantId: 'default', selfRegistrationEnabled: false, passwordRegistrationEnabled: false, googleAuthenticationEnabled: false, gitHubAuthenticationEnabled: false, defaultProfileIds: [], defaultAgentId: null, updatedAt: '2026-01-01T00:00:00Z', googleConfigured: false, gitHubConfigured: false });
    if (url.includes('/api/admin/modules')) return json([]);
    if (url.includes('/api/admin/agents')) return json([]);
    return json([]);
  });
  return requested;
}

afterEach(() => {
  vi.restoreAllMocks();
  sessionStorage.clear();
  window.history.pushState(null, '', '/admin');
});

describe('admin console gating by permission', () => {
  it('lands a person with only the audit permission on Audit and never asks for the settings, users or agents', async () => {
    const requested = signInAs([], ['lari.audit.read']);
    window.history.pushState(null, '', '/admin');

    render(page());

    expect(await screen.findByRole('heading', { level: 1, name: 'Audit' })).toBeInTheDocument();
    expect(requested.filter((entry) => /admin\/(settings|users|agents)/.test(entry))).toEqual([]);
    expect(requested.some((entry) => entry.includes('/api/admin/users'))).toBe(false);
    expect(requested.some((entry) => entry.includes('/api/admin/agents'))).toBe(false);
    expect(screen.queryByRole('menuitem', { name: /Users/ })).toBeNull();
  });

  it('shows the permission-denied state when the person may open no console screen', async () => {
    signInAs(['Viewer'], ['lari.runs.execute']);
    window.history.pushState(null, '', '/admin/users');

    render(page());

    expect(await screen.findByText('Your access profile does not open this page.')).toBeInTheDocument();
    expect(screen.getAllByRole('button', { name: 'Back to home' }).length).toBeGreaterThan(1);
expect(screen.queryByRole('button', { name: /New access profile|Save user/ })).toBeNull();
  });

  it('shows the permission-denied state in place for an explicit address the person cannot open', async () => {
    signInAs([], ['lari.audit.read']);
    window.history.pushState(null, '', '/admin/users');

    render(page());

    expect(await screen.findByText('Your access profile does not open this page.')).toBeInTheDocument();
    expect(window.location.pathname).toBe('/admin/users');
    // The menu still offers what they can open.
    expect(screen.getByRole('menuitem', { name: /Audit/ })).toBeInTheDocument();
  });

  it('lands the bare console address on the first screen the person can open', async () => {
    signInAs([], ['lari.audit.read']);
    window.history.pushState(null, '', '/admin');

    render(page());

    expect(await screen.findByRole('heading', { level: 1, name: 'Audit' })).toBeInTheDocument();
    expect(screen.queryByText('Your access profile does not open this page.')).toBeNull();
  });

  it('offers the Access profiles screen to the Administrator role', async () => {
    signInAs(['Administrator'], []);
    window.history.pushState(null, '', '/admin/access-profiles');

    render(page());

    expect(await screen.findByRole('heading', { level: 1, name: 'Access profiles' })).toBeInTheDocument();
  });
});

describe("a person with only one screen's permission", () => {
  // Every other console request answers 403 permission_required, as the server does: the page must not ask for them.
  const SCREENS: Array<[string, string, string, string]> = [
    ['users', 'lari.profiles.manage', '/admin/users', 'Users'],
    ['access profiles', 'lari.profiles.manage', '/admin/access-profiles', 'Access profiles'],
    ['agents', 'lari.agents.manage', '/admin/agents', 'Agents'],
    ['budgets', 'lari.billing.manage', '/admin/budgets', 'Spend'],
    ['rag', 'lari.knowledge.manage', '/admin/rag', 'RAG'],
    ['secrets', 'lari.secrets.manage', '/admin/secrets', 'Secrets'],
    ['analytics', 'lari.usage.read', '/admin/analytics', 'Spend'],
    ['audit', 'lari.audit.read', '/admin/security-audit', 'Audit'],
  ];
  const OWN: Record<string, string[]> = {
    'lari.profiles.manage': ['/api/admin/users', '/api/admin/access-profiles', '/api/admin/permissions'],
    'lari.agents.manage': ['/api/admin/agents', '/api/admin/agent-', '/api/admin/tools', '/api/admin/skills', '/api/admin/prompts', '/api/admin/placeholders', '/api/admin/hooks'],
    'lari.billing.manage': ['/api/admin/budgets', '/api/admin/pricing'],
    'lari.knowledge.manage': ['/api/admin/rag', '/api/admin/graph', '/api/admin/memory'],
    'lari.secrets.manage': ['/api/admin/secrets'],
    'lari.usage.read': ['/api/admin/usage', '/api/admin/analytics'],
    'lari.audit.read': ['/api/admin/security-audit'],
  };

  it.each(SCREENS)('%s opens with no error state and without a redirect', async (_name, permission, path, heading) => {
    sessionStorage.setItem('lari.access_token', 'token');
    sessionStorage.setItem('lari.tenant', 'default');
    const refused: string[] = [];
    vi.spyOn(global, 'fetch').mockImplementation(async (input) => {
      const url = String(input).replace(/^https?:\/\/[^/]+/, '');
      if (url.includes('/api/auth/status')) return json({ requiresBootstrap: false, tenantMode: 'SingleTenant', registrationEnabled: false, passwordRegistrationEnabled: true, googleAuthenticationEnabled: false, gitHubAuthenticationEnabled: false, googleConfigured: false, gitHubConfigured: false });
      if (url.includes('/api/auth/me')) return json(profileWith([], [permission]));
      if (url.includes('/api/auth/tenants')) return json([]);
      if (url.startsWith('/api/admin/') && !OWN[permission].some((prefix) => url.startsWith(prefix))) {
        refused.push(url);
        return json({ message: 'Permission required.', code: 'permission_required', permission: 'lari.system.configure' }, 403);
      }
      if (url.includes('/api/admin/access-profiles')) return json({ items: [], limits: { maxProfiles: 100, maxPerUser: 10 } });
      if (url.includes('/api/admin/permissions')) return json({ areas: [], hostLevel: [] });
      if (url.includes('/api/admin/budgets/progress')) return json({ generatedAtUtc: '2026-01-01T00:00:00Z', budgets: [] });
      return json([]);
    });
    window.history.pushState(null, '', path);

    render(page());

    expect(await screen.findByRole('heading', { level: 1, name: heading })).toBeInTheDocument();
    // The page-level loads (settings, modules, users, agents, budgets, collections) were not even asked for.
    expect(refused.filter((url) => url === '/api/admin/settings' || url === '/api/admin/modules')).toEqual([]);
    expect(screen.queryByText('Your access profile does not open this page.')).toBeNull();
    expect(window.location.pathname).toBe(path);
  });
});
