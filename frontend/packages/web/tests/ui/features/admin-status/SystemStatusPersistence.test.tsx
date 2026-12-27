import React from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { render, screen } from '@testing-library/react';
import { AuthProvider } from '../../../../dist/app/AuthContext.js';
import SystemStatusPanel from '../../../../dist/features/admin-status/SystemStatusPanel.js';
import type {
  AdminAgent,
  AdminBudget,
  HostPersistence,
  ModuleStatus,
  RagCollection,
  UserAccessProfile,
} from '../../../../dist/types/index.js';

function jsonResponse(body: unknown, ok = true) {
  return { ok, status: ok ? 200 : 404, json: async () => body } as Response;
}

function moduleStatus(overrides: Partial<ModuleStatus>): ModuleStatus {
  return {
    name: 'openrouter',
    displayName: 'OpenRouter',
    category: 'ModelProvider',
    requiredCategory: null,
    isCore: false,
    description: null,
    isEnabled: false,
    updatedAt: null,
    updatedBy: null,
    ...overrides,
  };
}

describe('SystemStatusPanel persistence and module states', () => {
  const originalFetch = global.fetch;

  afterEach(() => {
    global.fetch = originalFetch;
    sessionStorage.clear();
    vi.restoreAllMocks();
  });

  function mockFetch(persistence: HostPersistence | null, vectorStore: unknown = { active: null, candidates: [] }) {
    return vi.fn(async (input: RequestInfo | URL) => {
      const url = typeof input === 'string' ? input : input.toString();
      if (url.includes('/api/auth/status')) {
        return jsonResponse({
          requiresBootstrap: false,
          registrationEnabled: false,
          passwordRegistrationEnabled: true,
          googleAuthenticationEnabled: false,
          gitHubAuthenticationEnabled: false,
          googleConfigured: false,
          gitHubConfigured: false,
        });
      }
      if (url.endsWith('/api/admin/integrations/api-tools')) return jsonResponse([]);
      if (url.endsWith('/api/admin/integrations/mcp-servers')) return jsonResponse([]);
      if (url.endsWith('/api/admin/placeholders')) return jsonResponse([]);
      if (url.endsWith('/api/admin/modules/active-vector-store')) return jsonResponse(vectorStore);
      if (url.endsWith('/api/admin/modules/persistence')) {
        return persistence ? jsonResponse(persistence) : jsonResponse({ message: 'not found' }, false);
      }
      throw new Error(`Unexpected fetch call: ${url}`);
    });
  }

  function renderPanel(modules: ModuleStatus[], persistence: HostPersistence | null, vectorStore?: unknown) {
    global.fetch = mockFetch(persistence, vectorStore) as unknown as typeof fetch;
    return render(
      <AuthProvider>
        <SystemStatusPanel view="modules"
          agents={[] as AdminAgent[]}
          budgets={[] as AdminBudget[]}
          modules={modules}
          ragCollections={[] as RagCollection[]}
          users={[] as UserAccessProfile[]}
          onModulesChange={() => undefined}
          onError={() => undefined}
        />
      </AuthProvider>
    );
  }

  it('says the default host keeps its state in memory and how to change that', async () => {
    renderPanel([moduleStatus({})], { backend: 'memory', displayName: 'In memory', isDurable: false, configurationKey: null, storeType: null });

    expect(await screen.findByText('Persistence: In memory (default)')).toBeInTheDocument();
    expect(screen.getByText(/lost when the server restarts/i)).toBeInTheDocument();
    expect(screen.getByText('ConnectionStrings__Mongo', { selector: 'code' }).closest('details')).not.toBeNull();
    expect(screen.getByText(/Ask the server operator to connect a database/)).toBeInTheDocument();
    expect(screen.queryByText(/Redis/)).not.toBeInTheDocument();
    // No persistence module row, so nothing can claim a store is required.
    expect(screen.queryByText(/Required/)).not.toBeInTheDocument();
  });

  it('names MongoDB, PostgreSQL and a custom store as the persistence backend', async () => {
    const cases: Array<[HostPersistence, string]> = [
      [{ backend: 'mongodb', displayName: 'MongoDB', isDurable: true, configurationKey: 'ConnectionStrings:Mongo', storeType: null }, 'Persistence: MongoDB'],
      [{ backend: 'postgresql', displayName: 'PostgreSQL', isDurable: true, configurationKey: null, storeType: null }, 'Persistence: PostgreSQL'],
      [{ backend: 'custom', displayName: 'Custom store', isDurable: true, configurationKey: null, storeType: 'Acme.Stores.UserStore' }, 'Persistence: Custom store'],
    ];
    for (const [persistence, title] of cases) {
      const { unmount } = renderPanel([moduleStatus({})], persistence);
      expect(await screen.findByText(title)).toBeInTheDocument();
      if (persistence.backend === 'mongodb') {
        expect(screen.getByText(/Configured by the server\. It holds users/)).toBeInTheDocument();
        // The key is machine text: it sits under "Technical details", not in the sentence.
        expect(screen.getByText('ConnectionStrings:Mongo', { selector: 'code' }).closest('details')).not.toBeNull();
        expect(screen.getByText(/agents, chat sessions and run history across restarts/)).toBeInTheDocument();
        expect(screen.queryByText(/Redis/)).not.toBeInTheDocument();
        expect(screen.queryByText(/lost when the server restarts/i)).not.toBeInTheDocument();
      }
      if (persistence.backend === 'custom') {
        expect(screen.getByText(/Acme\.Stores\.UserStore/)).toBeInTheDocument();
      }
      unmount();
    }
  });

  it('warns that the vector store retrieval uses is missing its settings', async () => {
    renderPanel([moduleStatus({})], null, {
      active: 'qdrant',
      candidates: [],
      resolved: { name: 'qdrant', displayName: 'Qdrant', state: 'not_configured', missingParameters: ['Endpoint'] },
    });

    expect(await screen.findByText('Vector store: Qdrant is not configured')).toBeInTheDocument();
    expect(screen.getByText(/fill in: Endpoint\./)).toBeInTheDocument();
  });

  it('names the vector store in use', async () => {
    renderPanel([moduleStatus({})], null, {
      active: null,
      candidates: [],
      resolved: { name: null, displayName: null, state: 'host_default', missingParameters: [] },
    });

    expect(await screen.findByText('Vector store in use: the server default')).toBeInTheDocument();
  });

  it('omits the summary when the API predates the persistence endpoint', async () => {
    renderPanel([moduleStatus({})], null);

    await screen.findByText('OpenRouter');
    expect(screen.queryByText(/^Persistence:/)).not.toBeInTheDocument();
  });

  const mongoCore = moduleStatus({
    name: 'mongodb',
    displayName: 'MongoDB',
    category: 'Persistence',
    isCore: true,
    isEnabled: true,
    hostConfigurationKey: 'ConnectionStrings:Mongo',
  });
  const mongoPersistence: HostPersistence = {
    backend: 'mongodb',
    displayName: 'MongoDB',
    isDurable: true,
    configurationKey: 'ConnectionStrings:Mongo',
    storeType: null,
  };

  it('shows the MongoDB persistence module as host-configured and durable, with no warning about Redis or memory', async () => {
    renderPanel([mongoCore, moduleStatus({})], mongoPersistence);

    expect(await screen.findByText('Persistence: MongoDB')).toBeInTheDocument();
    expect(screen.getByText('Server-configured')).toBeInTheDocument();
    expect(screen.getByText(/Configured by the server\. It stores this server's state/)).toBeInTheDocument();
    expect(screen.queryByText(/Redis/)).not.toBeInTheDocument();
    expect(screen.queryByText(/In memory/)).not.toBeInTheDocument();
    expect(screen.queryByText(/Required for the system to operate/)).not.toBeInTheDocument();
    expect(screen.queryByRole('switch', { name: /Enable MongoDB/i })).not.toBeInTheDocument();
  });

  it('names the provider, says it is durable and lists the areas that stay in memory', async () => {
    renderPanel([moduleStatus({})], {
      backend: 'postgresql',
      displayName: 'PostgreSQL',
      isDurable: true,
      configurationKey: null,
      storeType: null,
      coverage: { durable: ['Agents', 'Secrets'], inMemory: ['RAG catalog', 'Integration catalogs'] },
    });

    expect(await screen.findByText('Persistence: PostgreSQL')).toBeInTheDocument();
    expect(screen.getByText(/Kept after a restart, except these, which are lost: RAG catalog, Integration catalogs\./)).toBeInTheDocument();
  });

  it('shows Redis as an enabled ordinary module labelled locks and cache, and the summary says MongoDB', async () => {
    renderPanel(
      [mongoCore, moduleStatus({ name: 'redis', displayName: 'Redis (locks and cache)', category: 'Cache', isCore: false, isEnabled: true })],
      { ...mongoPersistence, coverage: { durable: ['Agents'], inMemory: [] } }
    );

    expect(await screen.findByText('Persistence: MongoDB')).toBeInTheDocument();
    expect(screen.getByText('Redis (locks and cache)')).toBeInTheDocument();
    expect(screen.getByRole('switch', { name: /Enable Redis \(locks and cache\)/i })).toBeChecked();
    expect(screen.queryByText(/lost when the server restarts/i)).not.toBeInTheDocument();
    expect(screen.getByText(/Kept after a restart\./)).toBeInTheDocument();
  });

  it('shows Redis next to MongoDB as an ordinary optional module, not as the persistence', async () => {
    renderPanel(
      [mongoCore, moduleStatus({ name: 'redis', displayName: 'Redis', category: 'Cache', isCore: false, isEnabled: true })],
      mongoPersistence
    );

    expect(await screen.findByText('Persistence: MongoDB')).toBeInTheDocument();
    // One Server-configured badge (MongoDB); Redis is a normal switchable module.
    expect(screen.getAllByText('Server-configured')).toHaveLength(1);
    expect(screen.getByRole('switch', { name: /Enable Redis/i })).toBeInTheDocument();
    expect(screen.queryByText(/Persistence: Redis/)).not.toBeInTheDocument();
  });

  it('shows a host-configured core module as such, never as required by the system', async () => {
    renderPanel([mongoCore], mongoPersistence);

    expect(await screen.findByText('Server-configured')).toBeInTheDocument();
    expect(screen.getByText(/Configured by the server\. It stores this server's state \(users, module settings, secrets and more\), so it cannot be turned off here; remove it from the server configuration to run without it\./)).toBeInTheDocument();
    expect(screen.queryByText(/Required for the system to operate/)).not.toBeInTheDocument();
    expect(screen.queryByText('Always enabled')).not.toBeInTheDocument();
    expect(screen.queryByRole('switch', { name: /Enable MongoDB/i })).not.toBeInTheDocument();
  });

  it('keeps the Required wording for a core module that is not a host persistence choice', async () => {
    renderPanel([moduleStatus({ name: 'distribution-control-plane', displayName: 'Distribution Control Plane', category: 'Distribution', isCore: true, isEnabled: true })], null);

    expect(await screen.findByText('Required by the framework — cannot be disabled.')).toBeInTheDocument();
    expect(screen.queryByText('Server-configured')).not.toBeInTheDocument();
  });

  it('flags a module with a required parameter that has no value as needing configuration', async () => {
    renderPanel([moduleStatus({ isEnabled: true, missingRequiredParameters: ['ApiKey'] })], null);

    // The field name is said in words and the amber line is the way into the Configure dialog.
    expect(await screen.findByRole('button', { name: 'API key missing' })).toBeInTheDocument();
    expect(screen.queryByText(/ApiKey/)).not.toBeInTheDocument();
    expect(screen.getByRole('switch', { name: /Enable OpenRouter/i })).toBeChecked();
  });

  it('shows Never changed for a module nobody changed instead of a time', async () => {
    renderPanel([moduleStatus({ updatedAt: null, updatedBy: null })], null);

    expect(await screen.findByText('Never changed')).toBeInTheDocument();
    expect(screen.queryByText('now')).not.toBeInTheDocument();
  });
});
