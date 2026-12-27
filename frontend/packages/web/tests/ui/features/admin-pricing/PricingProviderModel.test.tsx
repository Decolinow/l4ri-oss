import React from 'react';
import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { describe, it, afterEach, expect, vi } from 'vitest';
import { AuthProvider } from '../../../../dist/app/AuthContext.js';
import PricingPanel from '../../../../dist/features/admin-pricing/PricingPanel.js';
import type { ModuleStatus } from '../../../../dist/types/index.js';

function jsonResponse(body: unknown, ok = true) {
  return { ok, json: async () => body } as Response;
}

const emptyOverview = {
  overridesScope: 'host',
  catalog: { asOf: '2026-11-24', oldestAsOf: '2026-11-24', oldestAgeDays: 1, staleAfterDays: 120, isStale: false },
  units: [],
  kinds: ['chat', 'embedding', 'image'],
  items: [],
};

function moduleStatus(name: string, displayName: string, category: string, isEnabled = true): ModuleStatus {
  return { name, displayName, category, description: null, requiredCategory: null, isCore: false, isEnabled, updatedAt: '2026-01-01T00:00:00Z' } as ModuleStatus;
}

const modules = [
  moduleStatus('openrouter', 'OpenRouter', 'ModelProvider'),
  moduleStatus('anthropic', 'Anthropic', 'ModelProvider'),
  moduleStatus('bedrock', 'Amazon Bedrock', 'ModelProvider', false),
  moduleStatus('storage-local', 'Local storage', 'Storage'),
];

describe('Pricing: Add price for a model not listed, provider and model choices', () => {
  const originalFetch = global.fetch;

  afterEach(() => {
    global.fetch = originalFetch;
    sessionStorage.clear();
    vi.restoreAllMocks();
  });

  function mockFetch(
    catalogs: Record<string, unknown>,
    record: (method: string, url: string, body?: unknown) => void = () => undefined,
  ) {
    return vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = typeof input === 'string' ? input : input.toString();
      const method = init?.method || 'GET';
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
      if (method === 'GET' && url.endsWith('/api/admin/pricing/overview')) return jsonResponse(emptyOverview);
      const catalog = /\/api\/admin\/modules\/([^/]+)\/model-options\?kind=[a-z]+$/.exec(url);
      if (method === 'GET' && catalog) {
        record(method, url);
        return jsonResponse(catalogs[decodeURIComponent(catalog[1])] ?? { module: catalog[1], available: false, error: null, models: [] });
      }
      if (method === 'POST' && url.endsWith('/api/admin/pricing/overrides')) {
        const body = JSON.parse(String(init?.body));
        record(method, url, body);
        return jsonResponse({ id: 'new', updatedAt: '2026-01-01T00:00:00Z', updatedBy: 'admin', ...body });
      }
      throw new Error(`Unexpected fetch call: ${method} ${url}`);
    });
  }

  async function openNewOverride() {
    render(
      <AuthProvider>
        <PricingPanel modules={modules} onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>
    );
    await waitFor(() => expect(screen.getByText(/No prices yet/)).toBeInTheDocument());
    fireEvent.click(screen.getByRole('button', { name: /Add price$/i }));
  }

  // The model select is disabled while the catalog loads.
  async function openModelSelect() {
    await waitFor(() => expect(screen.getByLabelText('Model name')).toBeEnabled());
    fireEvent.mouseDown(screen.getByLabelText('Model name'));
  }

  async function fillPricesAndSave() {
    fireEvent.change(screen.getByLabelText('Input per 1M tokens'), { target: { value: '0.5' } });
    fireEvent.change(screen.getByLabelText('Output per 1M tokens'), { target: { value: '1.5' } });
    fireEvent.change(screen.getByLabelText('Why (note)'), { target: { value: 'own contract' } });
    await act(async () => {
      fireEvent.click(screen.getByRole('button', { name: /Save override/i }));
    });
  }

  async function chooseProvider(name: string | RegExp) {
    fireEvent.mouseDown(await within(await screen.findByRole('dialog')).findByLabelText('Provider'));
    fireEvent.click(await screen.findByRole('option', { name }));
  }

  it('lists the enabled model providers, with a custom entry, and no other module', async () => {
    global.fetch = mockFetch({}) as unknown as typeof fetch;
    await openNewOverride();

    fireEvent.mouseDown(await within(await screen.findByRole('dialog')).findByLabelText('Provider'));
    const names = (await screen.findAllByRole('option')).map((option) => option.textContent);
    expect(names).toEqual(['OpenRouter', 'Anthropic', 'Custom provider…']);
  });

  it('feeds the model from the catalog of the chosen provider and saves the choice', async () => {
    const calls: Array<{ method: string; url: string; body?: unknown }> = [];
    global.fetch = mockFetch({
      openrouter: {
        module: 'openrouter',
        available: true,
        error: null,
        models: [
          { id: 'openai/text-embedding-3-small', name: 'Embedding small', description: null },
          { id: 'openai/gpt-4o-mini', name: 'GPT-4o mini', description: null },
        ],
      },
    }, (method, url, body) => calls.push({ method, url, body })) as unknown as typeof fetch;
    await openNewOverride();

    await chooseProvider('OpenRouter');
    await waitFor(() => expect(calls.some((call) => call.url.endsWith('/api/admin/modules/openrouter/model-options?kind=chat'))).toBe(true));
    await openModelSelect();
    fireEvent.click(await screen.findByRole('option', { name: /Embedding small/ }));

    await fillPricesAndSave();
    await waitFor(() => expect(calls.some((call) => call.method === 'POST')).toBe(true));
    expect(calls.find((call) => call.method === 'POST')?.body).toMatchObject({
      provider: 'openrouter',
      modelName: 'openai/text-embedding-3-small',
    });
  });

  it('asks the catalog for the chosen kind again when the kind changes', async () => {
    const calls: Array<{ method: string; url: string }> = [];
    global.fetch = mockFetch({}, (method, url) => calls.push({ method, url })) as unknown as typeof fetch;
    await openNewOverride();

    await chooseProvider('OpenRouter');
    await waitFor(() => expect(calls.some((call) => call.url.endsWith('/openrouter/model-options?kind=chat'))).toBe(true));
    fireEvent.mouseDown(within(screen.getByRole('dialog')).getByRole('combobox', { name: 'Kind' }));
    fireEvent.click(await screen.findByTitle(/^image/i));

    await waitFor(() => expect(calls.some((call) => call.url.endsWith('/openrouter/model-options?kind=image'))).toBe(true));
  });

  it('takes a model that is not in the catalog through the custom entry', async () => {
    const calls: Array<{ method: string; url: string; body?: unknown }> = [];
    global.fetch = mockFetch({
      openrouter: { module: 'openrouter', available: true, error: null, models: [{ id: 'openai/gpt-4o-mini', name: 'GPT-4o mini' }] },
    }, (method, url, body) => calls.push({ method, url, body })) as unknown as typeof fetch;
    await openNewOverride();

    await chooseProvider('OpenRouter');
    await openModelSelect();
    fireEvent.click(await screen.findByRole('option', { name: 'Custom model name…' }));
    fireEvent.change(await screen.findByLabelText('Model name (custom)'), { target: { value: 'my-embedding' } });

    await fillPricesAndSave();
    await waitFor(() => expect(calls.some((call) => call.method === 'POST')).toBe(true));
    expect(calls.find((call) => call.method === 'POST')?.body).toMatchObject({ provider: 'openrouter', modelName: 'my-embedding' });
  });

  it('falls back to a text field with a hint when the provider has no catalog', async () => {
    global.fetch = mockFetch({}) as unknown as typeof fetch;
    await openNewOverride();

    await chooseProvider('Anthropic');
    expect(await screen.findByText(/model list of this provider is not available/)).toBeInTheDocument();
    fireEvent.change(screen.getByPlaceholderText('E.g.: text-embedding-3-small'), { target: { value: 'any-model' } });
    expect((screen.getByPlaceholderText('E.g.: text-embedding-3-small') as HTMLInputElement).value).toBe('any-model');
  });

  it('accepts a provider this host does not run through the custom entry and keeps the model free text', async () => {
    const calls: Array<{ method: string; url: string; body?: unknown }> = [];
    global.fetch = mockFetch({}, (method, url, body) => calls.push({ method, url, body })) as unknown as typeof fetch;
    await openNewOverride();

    await chooseProvider('Custom provider…');
    fireEvent.change(await screen.findByPlaceholderText('E.g.: openrouter'), { target: { value: 'self-hosted' } });
    fireEvent.change(screen.getByPlaceholderText('E.g.: text-embedding-3-small'), { target: { value: 'bge-small' } });

    await fillPricesAndSave();
    await waitFor(() => expect(calls.some((call) => call.method === 'POST')).toBe(true));
    expect(calls.find((call) => call.method === 'POST')?.body).toMatchObject({ provider: 'self-hosted', modelName: 'bge-small' });
    expect(calls.some((call) => call.url.includes('/model-options'))).toBe(false);
  });
});
