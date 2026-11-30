import React from 'react';
import { act, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { AuthProvider } from '../../../../dist/app/AuthContext.js';
import MemoryPolicyAdminPanel from '../../../../dist/features/admin-memory-policy/MemoryPolicyAdminPanel.js';

function jsonResponse(body: unknown, ok = true, status = 200) {
  return { ok, status, headers: new Headers(), json: async () => body } as unknown as Response;
}

const basePolicy = {
  tenantId: 'default',
  agentId: null,
  isEnabled: true,
  retentionDays: 30,
  updatedAt: '2026-01-01T00:00:00Z',
  updatedBy: 'admin',
};

const rankingPolicy = {
  tenantId: 'default', agentId: null, strategy: 'ScoreMerge', topKPerBackend: 20, finalTopK: 5, minScore: null,
  recencyHalfLifeHours: 0, importanceWeight: 0, enableCrossEncoderRerank: false, rerankModelId: null,
  autoInjectIntoContext: false, autoInjectTokenBudget: null, updatedAt: '2026-01-01T00:00:00Z', updatedBy: 'system',
};

const providers = [
  { name: 'Anthropic', defaultModelId: 'claude-default', models: [
    { id: 'claude-small', name: 'Claude Small', supportedParameters: [] },
    { id: 'claude-large', name: 'claude-large', supportedParameters: [] },
  ] },
  { name: 'Google Gemini', defaultModelId: 'gemini-check', models: [{ id: 'gemini-check', name: 'gemini-check', supportedParameters: [] }] },
];

const effectiveStatus = {
  extractionEnabled: true,
  hostEnabled: true,
  policySwitch: 'inherit',
  extraction: { provider: 'anthropic', model: 'claude-host', source: 'host' },
  verification: {
    mode: 'Relations', modeSource: 'host', inheritsExtraction: true, target: { provider: 'anthropic', model: 'claude-host', source: 'host' },
  },
  entitiesAvailable: true, recallEnabled: false, canReadOtherUsers: false, jobs: {},
};

interface Setup {
  graphExtraction?: unknown;
  providersResponse?: () => Response;
  status?: unknown;
  putResponse?: (body: Record<string, unknown>) => Response;
}

function createFetch(setup: Setup = {}) {
  const policyPuts: Array<{ url: string; body: Record<string, unknown> }> = [];
  const fetchMock = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
    const url = typeof input === 'string' ? input : input.toString();
    const method = init?.method || 'GET';
    if (url.includes('/api/auth/status')) {
      return jsonResponse({ requiresBootstrap: false, registrationEnabled: false, passwordRegistrationEnabled: true, googleAuthenticationEnabled: false, gitHubAuthenticationEnabled: false, googleConfigured: false, gitHubConfigured: false });
    }
    if (method === 'GET' && url.endsWith('/api/admin/memory-policy')) return jsonResponse({ ...basePolicy, graphExtraction: setup.graphExtraction ?? null });
    if (method === 'GET' && url.includes('/api/admin/memory-policy?agentId=')) return jsonResponse({ ...basePolicy, agentId: 'a1', graphExtraction: null });
    if (method === 'GET' && url.includes('/api/admin/memory/ranking-policy')) return jsonResponse(rankingPolicy);
    if (method === 'GET' && url.endsWith('/api/admin/agent-providers')) return setup.providersResponse ? setup.providersResponse() : jsonResponse(providers);
    if (method === 'GET' && url.endsWith('/api/admin/memory/graph/status')) return jsonResponse(setup.status ?? effectiveStatus);
    if (method === 'GET' && url.endsWith('/api/admin/agents')) return jsonResponse([{ id: 'a1', name: 'Support agent' }]);
    if (method === 'GET' && url.includes('/api/admin/memory-policy/audit')) return jsonResponse([]);
    if (method === 'PUT' && url.includes('/api/admin/memory-policy')) {
      const body = JSON.parse(String(init?.body));
      policyPuts.push({ url, body });
      return setup.putResponse ? setup.putResponse(body) : jsonResponse({ ...basePolicy, ...body, graphExtraction: body.graphExtraction ?? null });
    }
    if (method === 'PUT' && url.includes('/api/admin/memory/ranking-policy')) return jsonResponse(rankingPolicy);
    throw new Error(`Unexpected fetch call: ${method} ${url}`);
  });
  return { fetchMock, policyPuts };
}

async function renderPanel(setup: Setup = {}, handlers: { onNotice?: (m: string) => void; onError?: (m: string | null) => void } = {}) {
  const { fetchMock, policyPuts } = createFetch(setup);
  global.fetch = fetchMock as unknown as typeof fetch;
  render(
    <AuthProvider>
      <MemoryPolicyAdminPanel modules={[]} onNotice={handlers.onNotice ?? (() => undefined)} onError={handlers.onError ?? (() => undefined)} />
    </AuthProvider>
  );
  await screen.findByText('Memory graph extraction');
  return { fetchMock, policyPuts };
}

async function choose(name: string, option: string) {
  fireEvent.mouseDown(screen.getByRole('combobox', { name }));
  fireEvent.click(await screen.findByRole('option', { name: option }));
}

describe('Memory graph extraction section of the tenant memory policy', () => {
  const originalFetch = global.fetch;

  afterEach(() => {
    global.fetch = originalFetch;
    sessionStorage.clear();
    vi.restoreAllMocks();
  });

  it('shows the section on the tenant policy, following the host in every field when nothing is stored', async () => {
    await renderPanel();

    expect(screen.getByRole('combobox', { name: 'Extraction for this tenant' })).toBeInTheDocument();
    expect(screen.getByText('Follow the host setting')).toBeInTheDocument();
    expect(screen.getByRole('combobox', { name: 'Extraction provider' })).toBeInTheDocument();
    expect(screen.getByRole('combobox', { name: 'Verification provider' })).toBeInTheDocument();
    expect(screen.getByRole('combobox', { name: 'Verification mode' })).toBeInTheDocument();
    expect(screen.getByRole('spinbutton', { name: 'Minimum confidence' })).toHaveValue(null);
    expect(screen.getByText(/master switch/)).toBeInTheDocument();
  });

  it('says what is in effect now and where it comes from', async () => {
    await renderPanel();

    const effective = await screen.findByLabelText('Effective extraction settings');
    expect(effective).toHaveTextContent('In effect now: extraction by anthropic · claude-host (host setting)');
    expect(effective).toHaveTextContent('verification Relations by the extraction provider and model');
  });

  it('explains that the host switch is off instead of promising an effect', async () => {
    await renderPanel({ status: { ...effectiveStatus, extractionEnabled: false, hostEnabled: false, policySwitch: null, extraction: null, verification: null } });

    expect(await screen.findByText(/The host has the memory graph off/)).toBeInTheDocument();
  });

  it('loads a stored choice into the fields', async () => {
    await renderPanel({
      graphExtraction: {
        enabled: 'off', provider: 'anthropic', model: 'claude-small', verificationProvider: 'google-gemini', verificationModel: 'gemini-check',
        verificationMode: 'All', minConfidence: 0.8,
      },
    });

    expect(screen.getByText('Off for this tenant')).toBeInTheDocument();
    // The canonical module name (google-gemini) matches the catalog name (Google Gemini).
    await waitFor(() => expect(screen.getByRole('combobox', { name: 'Verification provider' }).closest('.ant-select')).toHaveTextContent('Google Gemini'));
    expect(screen.getByRole('combobox', { name: 'Extraction provider' }).closest('.ant-select')).toHaveTextContent('Anthropic');
    expect(screen.getByRole('spinbutton', { name: 'Minimum confidence' })).toHaveValue(0.8);
  });

  it('saves the chosen provider, model and switch with the tenant policy', async () => {
    const notices: string[] = [];
    const { policyPuts } = await renderPanel({}, { onNotice: (message) => notices.push(message) });

    await choose('Extraction for this tenant', 'On (when the host has it on)');
    await choose('Extraction provider', 'Anthropic');
    await choose('Extraction model', 'Claude Small (claude-small)');
    await choose('Verification mode', 'Off');
    fireEvent.change(screen.getByRole('spinbutton', { name: 'Minimum confidence' }), { target: { value: '0.75' } });
    await act(async () => {
      fireEvent.click(screen.getByRole('button', { name: /Save tenant policy/i }));
    });

    await waitFor(() => expect(policyPuts).toHaveLength(1));
    expect(policyPuts[0].body.graphExtraction).toEqual({
      enabled: 'on', provider: 'Anthropic', model: 'claude-small', verificationProvider: null, verificationModel: null,
      verificationMode: 'Off', minConfidence: 0.75,
    });
    await waitFor(() => expect(notices).toContain('Tenant memory policy saved.'));
  });

  it('clears the model when the provider changes, because a model belongs to its provider', async () => {
    const { policyPuts } = await renderPanel({ graphExtraction: { enabled: 'inherit', provider: 'anthropic', model: 'claude-small', verificationProvider: null, verificationModel: null, verificationMode: null, minConfidence: null } });

    await waitFor(() => expect(screen.getByRole('combobox', { name: 'Extraction provider' }).closest('.ant-select')).toHaveTextContent('Anthropic'));
    await choose('Extraction provider', 'Google Gemini');
    await act(async () => {
      fireEvent.click(screen.getByRole('button', { name: /Save tenant policy/i }));
    });

    await waitFor(() => expect(policyPuts).toHaveLength(1));
    expect(policyPuts[0].body.graphExtraction).toMatchObject({ provider: 'Google Gemini', model: null });
  });

  it('sends no model without a provider', async () => {
    const { policyPuts } = await renderPanel();

    await act(async () => {
      fireEvent.click(screen.getByRole('button', { name: /Save tenant policy/i }));
    });

    await waitFor(() => expect(policyPuts).toHaveLength(1));
    expect(policyPuts[0].body.graphExtraction).toMatchObject({ provider: null, model: null, verificationProvider: null, verificationModel: null });
  });

  it('shows the clear message of a rejected choice and does not report a save', async () => {
    const notices: string[] = [];
    const errors: Array<string | null> = [];
    const { policyPuts } = await renderPanel(
      {
        putResponse: () => jsonResponse({ code: 'unknown_model', message: "The model 'nope' is not a model of the provider 'anthropic'." }, false, 400),
        graphExtraction: { enabled: 'inherit', provider: 'anthropic', model: 'nope', verificationProvider: null, verificationModel: null, verificationMode: null, minConfidence: null },
      },
      { onNotice: (message) => notices.push(message), onError: (message) => errors.push(message) },
    );

    await act(async () => {
      fireEvent.click(screen.getByRole('button', { name: /Save tenant policy/i }));
    });

    await waitFor(() => expect(policyPuts).toHaveLength(1));
    await waitFor(() => expect(errors.some((message) => message?.includes("is not a model of the provider 'anthropic'"))).toBe(true));
    expect(notices).not.toContain('Tenant memory policy saved.');
  });

  it('falls back to typed names when the provider catalog is not available to the caller', async () => {
    const { policyPuts } = await renderPanel({ providersResponse: () => jsonResponse({ message: 'forbidden' }, false, 403) });

    await waitFor(() => expect(screen.getByRole('textbox', { name: 'Extraction provider' })).toBeInTheDocument());
    fireEvent.change(screen.getByRole('textbox', { name: 'Extraction provider' }), { target: { value: 'anthropic' } });
    await act(async () => {
      fireEvent.click(screen.getByRole('button', { name: /Save tenant policy/i }));
    });

    await waitFor(() => expect(policyPuts).toHaveLength(1));
    expect(policyPuts[0].body.graphExtraction).toMatchObject({ provider: 'anthropic' });
  });

  it('does not offer the section on the agent override, and saves that override without it', async () => {
    const { policyPuts } = await renderPanel();

    fireEvent.click(screen.getByRole('tab', { name: /Agent override/i }));
    await choose('Agent policy target', 'Support agent');
    await screen.findByText('Per-agent override (optional)');
    expect(screen.queryByText('Memory graph extraction')).not.toBeInTheDocument();

    await act(async () => {
      fireEvent.click(screen.getByRole('button', { name: /Save agent override/i }));
    });

    await waitFor(() => expect(policyPuts).toHaveLength(1));
    expect(policyPuts[0].url).toContain('agentId=a1');
    expect(policyPuts[0].body).not.toHaveProperty('graphExtraction');
  });
});
