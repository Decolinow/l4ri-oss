import React from 'react';
import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { AuthProvider } from '../../../../dist/app/AuthContext.js';
import PricingPanel from '../../../../dist/features/admin-pricing/PricingPanel.js';
import { clickRowAction } from '../../rowActionHelper';

vi.setConfig({ testTimeout: 60000 });

function jsonResponse(body: unknown, ok = true, status = 200) {
  return { ok, status, json: async () => body, text: async () => JSON.stringify(body) } as Response;
}

const authStatus = {
  requiresBootstrap: false,
  registrationEnabled: false,
  passwordRegistrationEnabled: true,
  googleAuthenticationEnabled: false,
  gitHubAuthenticationEnabled: false,
  googleConfigured: false,
  gitHubConfigured: false,
};

const overview = {
  overridesScope: 'host',
  catalog: { asOf: '2026-11-24', oldestAsOf: '2026-06-01', oldestAgeDays: 200, staleAfterDays: 120, isStale: true },
  units: [],
  kinds: ['chat', 'embedding', 'image'],
  items: [
    {
      key: 'anthropic/claude-opus-5-5', provider: 'anthropic', modelId: 'claude-opus-5-5', displayName: 'Claude Opus 5.5', kind: 'chat', currency: 'USD',
      effective: { source: 'override', currency: 'USD', prices: { per_1m_input_tokens: 5, per_1m_output_tokens: 25 } },
      table: { source: 'catalog', currency: 'USD', prices: { per_1m_input_tokens: 4, per_1m_output_tokens: 20 } },
      override: { id: 'ov-1', kind: 'chat', note: 'Negotiated rate', updatedAt: '2026-11-20T10:00:00Z', updatedBy: '3f2c9a1e-7b40-4c2e-9d11-0a5b6c7d8e9f', updatedByName: 'Ana Example', currency: 'USD' },
      isVerified: true, catalogEntry: true, asOf: '2026-11-24', ageDays: 1, isStale: false, usedByAgents: ['Support'],
    },
    {
      key: 'anthropic/claude-sonnet-5-5', provider: 'anthropic', modelId: 'claude-sonnet-5-5', displayName: 'Claude Sonnet 5.5', kind: 'chat', currency: 'USD',
      effective: { source: 'host-config', currency: 'USD', prices: { per_1m_input_tokens: 2, per_1m_output_tokens: 10 } },
      table: { source: 'host-config', currency: 'USD', prices: { per_1m_input_tokens: 2, per_1m_output_tokens: 10 } },
      override: null, isVerified: true, catalogEntry: true, asOf: '2026-11-24', ageDays: 1, isStale: false, usedByAgents: [],
      configKey: 'Modules:anthropic:Pricing:claude-sonnet-5-5',
    },
    {
      key: 'self-hosted/my-llama', provider: 'self-hosted', modelId: 'my-llama', displayName: 'my-llama', kind: 'chat', currency: 'USD',
      effective: { source: 'unknown', currency: 'USD', prices: {} }, table: null, override: null,
      isVerified: false, unverifiedReason: 'Not listed.', catalogEntry: false, isStale: false, usedByAgents: ['Local agent', 'lari-demo-tmp-hooks'], unpricedGenerationCalls: 3,
    },
    {
      key: 'fal/flux-pro', provider: 'fal', modelId: 'flux-pro', displayName: 'Flux Pro', kind: 'image', currency: 'USD',
      effective: { source: 'catalog', currency: 'USD', prices: { per_image: 0.05 } },
      table: { source: 'catalog', currency: 'USD', prices: { per_image: 0.05 } },
      override: null, isVerified: true, catalogEntry: true, asOf: '2026-06-01', ageDays: 200, isStale: true, usedByAgents: [],
    },
  ],
};

describe('PricingPanel', () => {
  const originalFetch = global.fetch;
  afterEach(() => {
    global.fetch = originalFetch;
    sessionStorage.clear();
    vi.restoreAllMocks();
  });

  function setup(
    record: (method: string, url: string, body?: unknown) => void = () => undefined,
    canEdit = true,
    options: { data?: unknown; failReload?: boolean; errors?: string[] } = {},
  ) {
    let overviewReads = 0;
    global.fetch = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = typeof input === 'string' ? input : input.toString();
      const method = init?.method || 'GET';
      if (url.includes('/api/auth/status')) return jsonResponse(authStatus);
      if (method === 'GET' && url.endsWith('/api/admin/pricing/overview')) {
        overviewReads += 1;
        if (options.failReload && overviewReads > 1) return jsonResponse({ message: 'down' }, false, 503);
        return jsonResponse(options.data ?? overview);
      }
      record(method, url, init?.body ? JSON.parse(String(init.body)) : undefined);
      if (url.includes('/api/admin/pricing/overrides')) return jsonResponse({ id: 'ov-new' });
      throw new Error(`Unexpected fetch call: ${method} ${url}`);
    }) as unknown as typeof fetch;
    const notices: string[] = [];
    render(
      <AuthProvider>
        <PricingPanel canEdit={canEdit} onNotice={(message) => notices.push(message)} onError={(message) => { if (message) options.errors?.push(message); }} />
      </AuthProvider>
    );
    return notices;
  }

  /** The screen opens on the models the agents use. */
  async function showEveryModel() {
    const toggle = await screen.findByRole('switch', { name: 'Used by agents' });
    if (toggle.getAttribute('aria-checked') === 'true') fireEvent.click(toggle);
  }

  it('opens on the models the agents use, the ones without a price first', async () => {
    setup();
    expect(await screen.findByRole('switch', { name: 'Used by agents' })).toBeChecked();
    expect(screen.getByText('my-llama', { selector: 'strong' })).toBeInTheDocument();
    expect(screen.queryByText('Flux Pro')).toBeNull();
    const names = Array.from(document.querySelectorAll('tbody tr strong')).map((node) => node.textContent);
    expect(names[0]).toBe('my-llama');
  });

  it('shows the shape of the table while the prices load and says so when they are slow', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    try {
      global.fetch = vi.fn((input: RequestInfo | URL) => {
        const url = typeof input === 'string' ? input : input.toString();
        if (url.includes('/api/auth/status')) return Promise.resolve(jsonResponse(authStatus));
        return new Promise<Response>(() => undefined);
      }) as unknown as typeof fetch;
      const { container } = render(
        <AuthProvider>
          <PricingPanel onNotice={() => undefined} onError={() => undefined} />
        </AuthProvider>,
      );

      expect(await screen.findByRole('status', { name: 'Loading prices' })).toBeInTheDocument();
      expect(container.querySelector('.ant-skeleton')).not.toBeNull();
      expect(screen.queryByText(/taking longer than usual/)).toBeNull();

      await act(async () => { vi.advanceTimersByTime(5100); });
      expect(screen.getByText(/Prices are taking longer than usual to load/)).toHaveAttribute('role', 'status');
    } finally {
      vi.useRealTimers();
    }
  });

  it('shows the price in force with its source, and the table price next to an override', async () => {
    setup();

    await showEveryModel();
    expect(await screen.findByText('Claude Opus 5.5')).toBeInTheDocument();
    expect(screen.getAllByText('Override').length).toBeGreaterThan(0);
    expect(screen.getAllByText('Server config').length).toBeGreaterThan(0);
    expect(screen.getAllByText('Unknown').length).toBeGreaterThan(0);
    expect(screen.getAllByText('Catalog').length).toBeGreaterThan(0);
    // The author is the display name (never the raw user id), the date follows on the same second line and the note has its own line.
    expect(screen.getByText(/^Ana Example · /)).toBeInTheDocument();
    expect(screen.queryByText(/3f2c9a1e/)).toBeNull();
    expect(screen.getByText('Negotiated rate')).toBeInTheDocument();
    // The table price an override replaces moves into the expandable row.
    fireEvent.click(within(screen.getByText('Claude Opus 5.5').closest('tr') as HTMLElement).getByRole('button', { name: /show details/i }));
    expect(await screen.findByText(/Catalog: in US\$\s4\.00 \/ out US\$\s20\.00/)).toBeInTheDocument();
    expect(screen.getByText(/Your price vs table: \+25%/)).toBeInTheDocument();
    expect(screen.getByText('Modules:anthropic:Pricing:claude-sonnet-5-5')).toBeInTheDocument();
    expect(screen.getByText('Cost shows as unknown')).toBeInTheDocument();
  });

  it('says a model without a price has none, never that it was verified', async () => {
    setup();
    await showEveryModel();
    const row = (await screen.findByText('my-llama', { selector: 'strong' })).closest('tr') as HTMLElement;
    expect(within(row).getByText('No price')).toBeInTheDocument();
    expect(within(row).queryByText('Verified')).toBeNull();
  });

  it('gives every row the same expand control, so none is left without one', async () => {
    setup();
    await showEveryModel();
    await screen.findByText('Claude Opus 5.5');

    expect(screen.getAllByRole('button', { name: /show details/i })).toHaveLength(overview.items.length);
    // A row with no extra price still explains what it is billed by and who uses it.
    fireEvent.click(screen.getAllByRole('button', { name: /show details/i })[3]);
    expect(await screen.findByText('Billed by')).toBeInTheDocument();
    expect(screen.getAllByText(/per image/i).length).toBeGreaterThan(0);
  });

  it('gives each price source its own tone: provider and catalog never share a colour', async () => {
    const provider = {
      key: 'openrouter/model-p', provider: 'openrouter', modelId: 'model-p', displayName: 'Model P', kind: 'chat', currency: 'USD',
      effective: { source: 'provider', currency: 'USD', prices: { per_1m_input_tokens: 1, per_1m_output_tokens: 2 } },
      table: { source: 'provider', currency: 'USD', prices: { per_1m_input_tokens: 1, per_1m_output_tokens: 2 } },
      override: null, isVerified: true, catalogEntry: false, isStale: false, usedByAgents: [],
    };
    setup(undefined, true, { data: { ...overview, items: [...overview.items, provider] } });
    await showEveryModel();
    await screen.findByText('Model P');

    const toneOf = (row: string, label: string) => {
      const tr = screen.getByText(row).closest('tr') as HTMLElement;
      return within(tr).getAllByText(label).map((node) => node.closest('[data-tone]')?.getAttribute('data-tone')).find(Boolean);
    };
    expect(toneOf('Model P', 'Provider')).toBe('info');
    expect(toneOf('Flux Pro', 'Catalog')).toBe('neutral');
    expect(toneOf('Claude Opus 5.5', 'Override')).toBe('success');
    expect(toneOf('Claude Sonnet 5.5', 'Server config')).toBe('warning');
    expect(toneOf('my-llama', 'Unknown')).toBe('error');
  });

  it('shows the summary and the notices once, on the Model prices tab only, the catalog note with how it is calculated', async () => {
    setup();
    await showEveryModel();
    await screen.findByText('Claude Opus 5.5');

    const prices = screen.getByRole('tabpanel', { name: /Model prices/ });
    expect(within(prices).getByText(/4 models; 1 overridden; 1 with no price/)).toBeInTheDocument();
    expect(prices.querySelectorAll('.lari-alert--info')).toHaveLength(0);
    expect(within(prices).queryByText(/Token prices are per 1M tokens/)).toBeNull();

    fireEvent.click(screen.getByRole('tab', { name: /^Overrides/ }));
    const overrides = await screen.findByRole('tabpanel', { name: /Overrides/ });
    expect(within(overrides).queryByText(/4 models; 1 overridden/)).toBeNull();
    expect(within(overrides).queryByText(/Token prices are per 1M tokens/)).toBeNull();
    expect(overrides.querySelectorAll('.lari-alert--info')).toHaveLength(0);
  });

  it('keeps the two switches together in one filter group and names the add button "Add price"', async () => {
    setup();
    await showEveryModel();
    await screen.findByText('Claude Opus 5.5');

    const group = document.querySelector('.pricing-filter-toggles') as HTMLElement;
    expect(group).not.toBeNull();
    expect(within(group).getByRole('switch', { name: 'Used by agents' })).toBeInTheDocument();
    expect(within(group).getByRole('switch', { name: 'No price' })).toBeInTheDocument();
    expect(group.closest('.pricing-filters')).not.toBeNull();
    expect(screen.getByRole('button', { name: /Add price$/ })).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: /a model not listed/i })).toBeNull();
  });

  it('uses one info alert in the override dialog and sections instead of fieldset legends', async () => {
    setup();
    await showEveryModel();
    await screen.findByText('Claude Opus 5.5');

    fireEvent.click(screen.getByRole('button', { name: /Edit override anthropic \/ claude-opus-5-5/i }));
    const dialog = await screen.findByRole('dialog');

    expect(dialog.querySelectorAll('.lari-alert--info')).toHaveLength(1);
    expect(within(dialog).getByText(/Overridden by Ana Example/)).toBeInTheDocument();
    expect(dialog.querySelector('fieldset')).toBeNull();
    expect(within(dialog).getByRole('heading', { name: 'Token prices (per 1M tokens)' })).toBeInTheDocument();
    expect(within(dialog).getByRole('heading', { name: 'Long-context tiers' })).toBeInTheDocument();
  });

  it('keeps the host configuration key out of the sentence: a copy chip in the row and a technical-details note in the explainer', async () => {
    setup();
    await showEveryModel();
    await screen.findByText('Claude Opus 5.5');
    expect(screen.getByRole('button', { name: 'Copy configuration key' })).toBeInTheDocument();

    fireEvent.click(screen.getByRole('tab', { name: /How prices are resolved/ }));
    const explainer = await screen.findByRole('tabpanel', { name: /How prices are resolved/ });
    expect(explainer.querySelector('details.lari-technical-details')).not.toBeNull();
    expect(explainer.querySelector('li code')).toBeNull();
  });

  it('only shows the prices without the host-level permission', async () => {
    setup(() => undefined, false);
    await showEveryModel();
    await screen.findByText('Claude Opus 5.5');

    expect(screen.getByText(/You can read the prices but not change them/)).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: /Add price$/i })).toBeNull();
    expect(screen.queryByRole('button', { name: /Override price|Edit override|Revert to/i })).toBeNull();
    // The permission is named in words, not by its raw id.
    expect(screen.getByText(/need the "Manage organizations" permission/)).toBeInTheDocument();
    expect(screen.queryByText(/lari\.organizations\.manage/)).toBeNull();
  });

  it('explains how prices are resolved on its own tab', async () => {
    setup();
    await showEveryModel();
    await screen.findByText('Claude Opus 5.5');
    expect(screen.queryByText(/replaces the table price completely/)).toBeNull();

    fireEvent.click(screen.getByRole('tab', { name: /How prices are resolved/ }));

    expect(await screen.findByText(/replaces the table price completely/)).toBeInTheDocument();
    expect(screen.getAllByText(/budgets cannot count it/).length).toBeGreaterThan(0);
    expect(screen.getByText(/never as zero/)).toBeInTheDocument();
    expect(screen.getByText(/Image, speech, transcription, video and avatar/)).toBeInTheDocument();
    expect(screen.getAllByText(/Overrides apply to the whole server/).length).toBeGreaterThan(0);
    expect(screen.queryByText('Claude Opus 5.5')).toBeNull();
  });

  it('keeps the summary above three tabs, the second with a count of the overrides in force', async () => {
    setup();
    await showEveryModel();
    await screen.findByText('Claude Opus 5.5');

    expect(screen.getByText(/4 models; 1 overridden; 1 with no price/)).toBeInTheDocument();
    expect(screen.getByRole('tablist')).toBeInTheDocument();
    expect(screen.getAllByRole('tab').map((tab) => tab.textContent)).toEqual(['Model prices', 'Overrides (2)', 'Search price', 'How prices are resolved']);
    expect(screen.getByRole('tab', { name: 'Model prices' })).toHaveAttribute('aria-selected', 'true');
  });

  it('names the tab list and links each tab to its single panel', async () => {
    setup();
    await showEveryModel();
    await screen.findByText('Claude Opus 5.5');

    expect(screen.getByRole('tablist', { name: 'Pricing views' })).toBeInTheDocument();
    expect(screen.getAllByRole('tabpanel')).toHaveLength(1);
    const panel = screen.getByRole('tabpanel');
    const tab = screen.getByRole('tab', { name: 'Model prices' });
    expect(panel).toHaveAttribute('aria-labelledby', tab.id);
    expect(tab).toHaveAttribute('aria-controls', panel.id);

    fireEvent.click(screen.getByRole('tab', { name: /^Overrides/ }));
    await screen.findByText('Negotiated rate');
    expect(screen.getAllByRole('tabpanel')).toHaveLength(1);
    expect(screen.getByRole('tabpanel')).toHaveAttribute('aria-labelledby', screen.getByRole('tab', { name: /^Overrides/ }).id);
  });

  it('reaches Show them from the keyboard (it is a button)', async () => {
    setup();
    await showEveryModel();
    await screen.findByText('Claude Opus 5.5');
    const show = screen.getByRole('button', { name: 'Show them' });
    expect(show.tagName).toBe('BUTTON');
  });

  it('explains that a call with no usable price is recorded as unpriced, never as free', async () => {
    setup();
    await showEveryModel();
    await screen.findByText('Claude Opus 5.5');
    fireEvent.click(screen.getByRole('tab', { name: 'How prices are resolved' }));
    expect(await screen.findByText(/recorded as unpriced/)).toBeInTheDocument();
    expect(screen.queryByText(/is not recorded/)).toBeNull();
  });

  it('edits and reverts an override under the identity it is stored with, even from a sibling row it also prices', async () => {
    const sibling = {
      ...overview.items[0],
      key: 'anthropic/claude-opus-5-5-20260101', modelId: 'claude-opus-5-5-20260101', displayName: 'claude-opus-5-5-20260101',
      override: { ...overview.items[0].override, provider: 'anthropic', modelName: 'claude-opus-5-5' },
    };
    const calls: Array<{ method: string; url: string; body?: unknown }> = [];
    setup((method, url, body) => calls.push({ method, url, body }), true, { data: { ...overview, items: [sibling] } });
    await screen.findByText('claude-opus-5-5-20260101');

    fireEvent.click(screen.getByRole('button', { name: /Edit override anthropic \/ claude-opus-5-5-20260101/i }));
    const dialog = await screen.findByRole('dialog');
    expect(within(dialog).getByText(/Applies to anthropic \/ claude-opus-5-5/)).toBeInTheDocument();
    await act(async () => {
      fireEvent.click(within(dialog).getByRole('button', { name: /Save override/i }));
    });
    await waitFor(() => expect(calls.some((call) => call.method === 'PUT')).toBe(true));
    expect(calls.find((call) => call.method === 'PUT')?.body).toMatchObject({ provider: 'anthropic', modelName: 'claude-opus-5-5' });
  });

  it('words the unknown-cost hint with the right article for the kind of the model', async () => {
    const unpricedImage = {
      key: 'fal/flux-new', provider: 'fal', modelId: 'flux-new', displayName: 'Flux New', kind: 'image', currency: 'USD',
      effective: { source: 'unknown', currency: 'USD', prices: {} }, table: null, override: null,
      isVerified: false, catalogEntry: false, isStale: false, usedByAgents: [],
    };
    setup(undefined, true, { data: { ...overview, items: [unpricedImage] } });
    await screen.findByText('Flux New');

    fireEvent.click(screen.getByRole('button', { name: /Override price fal \/ flux-new/i }));
    const dialog = await screen.findByRole('dialog');
    expect(within(dialog).getByText(/enter a price an image model is billed by/)).toBeInTheDocument();
    expect(dialog.textContent).not.toMatch(/a image/);
  });

  it('does not report a failed revert when only the reload after the delete fails', async () => {
    const errors: string[] = [];
    const calls: Array<{ method: string; url: string }> = [];
    const notices = setup((method, url) => calls.push({ method, url }), true, { failReload: true, errors });
    await showEveryModel();
    await screen.findByText('Claude Opus 5.5');

    await clickRowAction('Revert to catalog price', 'anthropic / claude-opus-5-5');
    await screen.findByText(/goes back to its catalog price/);
    fireEvent.click(screen.getAllByRole('button', { name: /Revert to catalog price/i }).at(-1)!);

    await waitFor(() => expect(calls.some((call) => call.method === 'DELETE')).toBe(true));
    await waitFor(() => expect(errors.length).toBeGreaterThan(0));
    expect(notices.some((notice) => /back to its table price/.test(notice))).toBe(true);
    expect(errors.join(' ')).toMatch(/could not be reloaded/);
    expect(errors.join(' ')).not.toMatch(/Failed to revert/);
  });

  it('lists only the overrides in force on the Overrides tab, with who, when and why', async () => {
    const calls: Array<{ method: string; url: string }> = [];
    setup((method, url) => calls.push({ method, url }));
    await showEveryModel();
    await screen.findByText('Claude Opus 5.5');

    fireEvent.click(screen.getByRole('tab', { name: /^Overrides/ }));

    expect(await screen.findByText('Negotiated rate')).toBeInTheDocument();
    expect(screen.getByText('Ana Example')).toBeInTheDocument();
    expect(screen.getByText('Claude Sonnet 5.5')).toBeInTheDocument();
    expect(screen.getByText('Modules:anthropic:Pricing:claude-sonnet-5-5')).toBeInTheDocument();
    expect(screen.getByText('Server configuration')).toBeInTheDocument();
    expect(screen.queryByText('my-llama')).toBeNull();
    expect(screen.queryByText('Flux Pro')).toBeNull();
    expect(screen.getByRole('button', { name: /Edit override anthropic \/ claude-opus-5-5/i })).toBeInTheDocument();
    // Reverting is a quiet inline icon button (not a red menu entry), named after the price it goes back to.
    const revert = screen.getByRole('button', { name: 'Revert to catalog price anthropic / claude-opus-5-5' });
    expect(revert).not.toHaveClass('ant-btn-dangerous');
    expect(revert.querySelector('.anticon-undo')).not.toBeNull();
    // The Host config row is read-only.
    expect(screen.queryByRole('button', { name: /(Edit|Revert).*anthropic \/ claude-sonnet-5-5/i })).toBeNull();

    fireEvent.click(screen.getByRole('button', { name: /Add override/i }));
    expect(await screen.findByRole('dialog')).toBeInTheDocument();
    expect(calls.filter((call) => call.method !== 'GET')).toEqual([]);
  });

  it('keeps the filters when switching tabs and back', async () => {
    setup();
    await showEveryModel();
    await screen.findByText('Claude Opus 5.5');
    fireEvent.click(screen.getByRole('button', { name: 'Show them' }));
    await waitFor(() => expect(screen.queryByText('Claude Opus 5.5')).toBeNull());

    fireEvent.click(screen.getByRole('tab', { name: /^Overrides/ }));
    await screen.findByText('Negotiated rate');
    fireEvent.click(screen.getByRole('tab', { name: 'Model prices' }));

    await showEveryModel();
    expect(await screen.findByText('my-llama')).toBeInTheDocument();
    expect(screen.queryByText('Claude Opus 5.5')).toBeNull();
    expect(screen.getByText(/1 of 4 models match the filters/)).toBeInTheDocument();
  });

  it('follows the view and reports the change when the address owns it (deep link)', async () => {
    global.fetch = vi.fn(async (input: RequestInfo | URL) => {
      const url = typeof input === 'string' ? input : input.toString();
      if (url.includes('/api/auth/status')) return jsonResponse(authStatus);
      return jsonResponse(overview);
    }) as unknown as typeof fetch;
    const changes: string[] = [];
    render(
      <AuthProvider>
        <PricingPanel view="overrides" onViewChange={(next) => changes.push(next)} onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>
    );

    expect(await screen.findByText('Negotiated rate')).toBeInTheDocument();
    expect(screen.getByRole('tab', { name: /^Overrides/ })).toHaveAttribute('aria-selected', 'true');
    fireEvent.click(screen.getByRole('tab', { name: 'Model prices' }));
    expect(changes).toEqual(['prices']);
  });

  it('shows the overrides read-only, without Add override, without the host-level permission', async () => {
    setup(() => undefined, false);
    await showEveryModel();
    await screen.findByText('Claude Opus 5.5');

    fireEvent.click(screen.getByRole('tab', { name: /^Overrides/ }));

    expect(await screen.findByText('Negotiated rate')).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: /Add override|Edit override|Revert to/i })).toBeNull();
  });

  it('finds models used by agents that have no price', async () => {
    setup();
    await showEveryModel();
    await screen.findByText('Claude Opus 5.5');

    expect(screen.getByText(/1 model used by your agents has no price/)).toBeInTheDocument();
    fireEvent.click(screen.getByRole('button', { name: 'Show them' }));

    await waitFor(() => expect(screen.queryByText('Claude Opus 5.5')).toBeNull());
    expect(screen.getByText('my-llama')).toBeInTheDocument();
    expect(screen.getByText('Used by 1 agent, on or off')).toBeInTheDocument();
    expect(screen.getByText('3 unpriced generation calls')).toBeInTheDocument();
  });

  it('overrides a price with a before-and-after preview, a required note and a typed field per dimension', async () => {
    const calls: Array<{ method: string; url: string; body?: unknown }> = [];
    setup((method, url, body) => calls.push({ method, url, body }));
    await showEveryModel();
    await screen.findByText('Claude Sonnet 5.5');

    fireEvent.click(screen.getByRole('button', { name: /Override price anthropic \/ claude-sonnet-5-5/i }));
    const dialog = await screen.findByRole('dialog');
    for (const label of [
      'Input per 1M tokens', 'Output per 1M tokens', 'Cached input per 1M tokens', 'Cache write per 1M tokens (5 min)',
      'Cache write per 1M tokens (1 hour)',
    ]) {
      expect(within(dialog).getByLabelText(label)).toBeInTheDocument();
    }
    // A chat model is billed by tokens only: units its cost cannot use are not offered.
    for (const label of ['Audio input per 1M tokens', 'Per image', 'Per second', 'Per 1K characters', 'Per request']) {
      expect(within(dialog).queryByLabelText(label)).not.toBeInTheDocument();
    }
    expect(within(dialog).getByRole('status', { name: 'Cost preview' })).toHaveTextContent(/10k-in \/ 2k-out call: US\$\s0\.04.*→.*US\$\s0\.04/);

    fireEvent.change(within(dialog).getByLabelText('Input per 1M tokens'), { target: { value: '3' } });
    fireEvent.change(within(dialog).getByLabelText('Output per 1M tokens'), { target: { value: '12' } });
    expect(within(dialog).getByRole('status', { name: 'Cost preview' })).toHaveTextContent(/US\$\s0\.04.*→.*US\$\s0\.05/);

    // The note is required: saving stays blocked until it is filled.
    expect(within(dialog).getByRole('button', { name: /Save override/i })).toBeDisabled();
    fireEvent.change(within(dialog).getByLabelText('Why (note)'), { target: { value: 'Contract price' } });
    await act(async () => {
      fireEvent.click(within(dialog).getByRole('button', { name: /Save override/i }));
    });

    await waitFor(() => expect(calls.some((call) => call.method === 'POST')).toBe(true));
    expect(calls.find((call) => call.method === 'POST')).toMatchObject({
      url: expect.stringMatching(/\/api\/admin\/pricing\/overrides$/),
      body: {
        provider: 'anthropic', modelName: 'claude-sonnet-5-5', kind: 'chat', note: 'Contract price',
        prices: { per_1m_input_tokens: 3, per_1m_output_tokens: 12 },
      },
    });
  });

  it('shows the unit and a cost preview on media rows', async () => {
    setup();
    await showEveryModel();
    await screen.findByText('Flux Pro');

    // The media cost preview lives in the expandable row of a media model.
    const expanders = screen.getAllByRole('button', { name: /show details/i });
    fireEvent.click(expanders[expanders.length - 1]);
    expect(await screen.findByText(/1 image: US\$\s0\.05/)).toBeInTheDocument();
    expect(screen.getByText(/US\$\s0\.05 per image/i)).toBeInTheDocument();
  });

  it('overrides a media price per unit with a cost preview for the kind and offers only the units the kind can use', async () => {
    const calls: Array<{ method: string; url: string; body?: unknown }> = [];
    setup((method, url, body) => calls.push({ method, url, body }));
    await showEveryModel();
    await screen.findByText('Flux Pro');

    fireEvent.click(screen.getByRole('button', { name: /Override price fal \/ flux-pro/i }));
    const dialog = await screen.findByRole('dialog');
    for (const label of ['Per image', 'Per input image', 'Per request', 'Input per 1M tokens', 'Image output per 1M tokens']) {
      expect(within(dialog).getByLabelText(label)).toBeInTheDocument();
    }
    // Not usable by an image cost: cache rates, durations and characters (a megapixel price is usable: results carry their pixel size).
    for (const label of ['Cached input per 1M tokens', 'Per second', 'Per 1K characters']) {
      expect(within(dialog).queryByLabelText(label)).not.toBeInTheDocument();
    }
    expect(within(dialog).getByRole('status', { name: 'Cost preview' })).toHaveTextContent(/Cost of 1 image: US\$\s0\.05.*→.*US\$\s0\.05/);

    fireEvent.change(within(dialog).getByLabelText('Per image'), { target: { value: '0.09' } });
    expect(within(dialog).getByRole('status', { name: 'Cost preview' })).toHaveTextContent(/US\$\s0\.05.*→.*US\$\s0\.09/);
    fireEvent.change(within(dialog).getByLabelText('Why (note)'), { target: { value: 'Contract price' } });
    await act(async () => {
      fireEvent.click(within(dialog).getByRole('button', { name: /Save override/i }));
    });

    await waitFor(() => expect(calls.some((call) => call.method === 'POST')).toBe(true));
    expect(calls.find((call) => call.method === 'POST')?.body).toMatchObject({ kind: 'image', prices: { per_image: 0.09 } });
  });

  it('edits an existing override with PUT and shows who changed it', async () => {
    const calls: Array<{ method: string; url: string; body?: unknown }> = [];
    setup((method, url, body) => calls.push({ method, url, body }));
    await showEveryModel();
    await screen.findByText('Claude Opus 5.5');

    fireEvent.click(screen.getByRole('button', { name: /Edit override anthropic \/ claude-opus-5-5/i }));
    const dialog = await screen.findByRole('dialog');
    expect(within(dialog).getByText(/Overridden by Ana Example/)).toBeInTheDocument();
    expect((within(dialog).getByLabelText('Why (note)') as HTMLTextAreaElement).value).toBe('Negotiated rate');
    expect(within(dialog).getByText('Table price: US$ 4.00')).toBeInTheDocument();

    await act(async () => {
      fireEvent.click(within(dialog).getByRole('button', { name: /Save override/i }));
    });
    await waitFor(() => expect(calls.some((call) => call.method === 'PUT')).toBe(true));
    expect(calls.find((call) => call.method === 'PUT')?.url).toMatch(/\/api\/admin\/pricing\/overrides\/ov-1$/);
  });

  it('reverts to the table price after a confirmation', async () => {
    const calls: Array<{ method: string; url: string }> = [];
    const notices = setup((method, url) => calls.push({ method, url }));
    await showEveryModel();
    await screen.findByText('Claude Opus 5.5');

    await clickRowAction('Revert to catalog price', 'anthropic / claude-opus-5-5');
    expect(await screen.findByText(/goes back to its catalog price/)).toBeInTheDocument();
    expect(calls.some((call) => call.method === 'DELETE')).toBe(false);
    fireEvent.click(screen.getAllByRole('button', { name: /Revert to catalog price/i }).at(-1)!);

    await waitFor(() => expect(calls.some((call) => call.method === 'DELETE' && call.url.endsWith('/api/admin/pricing/overrides/ov-1'))).toBe(true));
    await waitFor(() => expect(notices.some((notice) => /back to its table price/.test(notice))).toBe(true));
  });
});
