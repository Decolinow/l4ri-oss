import React from 'react';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { AuthProvider } from '../../../../dist/app/AuthContext.js';
import ModulesPanel from '../../../../dist/features/admin-status/ModulesPanel.js';
import SkillsAdminPanel from '../../../../dist/features/admin-skills/SkillsAdminPanel.js';
import PromptsAdminPanel from '../../../../dist/features/admin-prompts/PromptsAdminPanel.js';
import PlaceholdersAdminPanel from '../../../../dist/features/admin-placeholders/PlaceholdersAdminPanel.js';
import SecretsAdminPanel from '../../../../dist/features/admin-secrets/SecretsAdminPanel.js';
import AccessProfilesPanel from '../../../../dist/features/admin-access-profiles/AccessProfilesPanel.js';

function jsonResponse(body: unknown, ok = true) {
  return { ok, json: async () => body } as Response;
}

const modules = [
  { name: 'qdrant', displayName: 'Qdrant', description: 'Vectors', category: 'VectorStorage', isEnabled: true, isCore: false },
  { name: 'redis', displayName: 'Redis cache', description: 'Cache', category: 'Cache', isEnabled: true, isCore: false },
];

describe('accessible names and loading states of the admin lists', () => {
  const originalFetch = global.fetch;

  afterEach(() => {
    global.fetch = originalFetch;
    sessionStorage.clear();
    vi.restoreAllMocks();
  });

  const answer = (path: (url: string) => Promise<Response>) => vi.fn(async (input: RequestInfo | URL) => {
    const url = typeof input === 'string' ? input : input.toString();
    if (url.includes('/api/auth/status')) return jsonResponse({ requiresBootstrap: false });
    return path(url);
  }) as unknown as typeof fetch;

  it('names the module in every Configure button', async () => {
    global.fetch = answer(async () => jsonResponse({}));
    render(
      <AuthProvider>
        <ModulesPanel modules={modules as never} onModulesChange={() => undefined} onError={() => undefined} />
      </AuthProvider>,
    );

    expect(await screen.findByRole('button', { name: 'Configure Qdrant' })).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Configure Redis cache' })).toBeInTheDocument();
  });

  it('reads a button by its words, not by the name of its icon', async () => {
    global.fetch = answer(async () => jsonResponse([]));
    render(<AuthProvider><SkillsAdminPanel onNotice={() => undefined} onError={() => undefined} /></AuthProvider>);

    // Exact names: "plus New skill" or "upload Import skill" would not match.
    expect((await screen.findAllByRole('button', { name: 'New skill' })).length).toBeGreaterThan(0);
    expect(screen.getByRole('button', { name: 'Import skill' })).toBeInTheDocument();
  });

  it.each([
    ['Loading skills', SkillsAdminPanel],
    ['Loading prompts', PromptsAdminPanel],
    ['Loading placeholders', PlaceholdersAdminPanel],
    ['Loading secrets', SecretsAdminPanel],
    ['Loading access profiles', AccessProfilesPanel],
  ])('%s shows the shape of the page while the list is on its way', async (label, Panel) => {
    global.fetch = answer(() => new Promise<Response>(() => undefined));
    render(<AuthProvider><Panel onNotice={() => undefined} onError={() => undefined} /></AuthProvider>);

    const busy = await screen.findByRole('status', { name: label });
    expect(busy).toHaveClass('lari-page-skeleton');
    expect(busy).toHaveAttribute('aria-busy', 'true');
  });
});
