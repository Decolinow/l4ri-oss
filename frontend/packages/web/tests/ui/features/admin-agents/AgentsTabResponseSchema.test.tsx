import React from 'react';
import { configure, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { describe, it, afterEach, expect, vi } from 'vitest';
import { AuthProvider } from '../../../../dist/app/AuthContext.js';
import { AgentsTab } from '../../../../dist/features/admin-agents/AgentsTab.js';
import {
  buildResponseSchemaFields,
  responseSchemaToDraft,
  validateResponseSchemaDraft,
} from '../../../../dist/features/admin-agents/agentResponseSchema.js';

// AgentsTab is a large form; mounting it exceeds the default per-test and per-wait budgets.
vi.setConfig({ testTimeout: 90000 });
configure({ asyncUtilTimeout: 10000 });

function jsonResponse(body: unknown, ok = true) {
  return { ok, json: async () => body } as Response;
}

const schema = {
  type: 'object',
  properties: { label: { type: 'string' } },
  required: ['label'],
  additionalProperties: false,
};

const baseAgent = {
  id: 'agent-1',
  name: 'Writer',
  description: 'Writes things',
  systemPrompt: 'You write.',
  chatClientName: 'openrouter',
  modelId: 'openai/gpt-4o-mini',
  isEnabled: true,
  isShared: false,
  toolNames: [],
  knowledgeBases: [],
  tags: [],
  delegationTargetIds: [],
};

const agentWithSchema = { ...baseAgent, responseSchema: { name: 'classification', schema, strict: true } };

describe('response schema helpers', () => {
  const draft = (patch: Partial<ReturnType<typeof responseSchemaToDraft>>) => ({
    ...responseSchemaToDraft(null),
    enabled: true,
    ...patch,
  });

  it('turns a stored schema into an editable draft and an absent one into a disabled draft', () => {
    expect(responseSchemaToDraft(null)).toEqual({ enabled: false, name: '', schemaText: '', strict: true });
    const stored = responseSchemaToDraft({ name: 'classification', schema, strict: false });
    expect(stored).toMatchObject({ enabled: true, name: 'classification', strict: false });
    expect(JSON.parse(stored.schemaText)).toEqual(schema);
  });

  it('names the field and the problem for a bad name or document', () => {
    expect(validateResponseSchemaDraft(undefined)).toBeNull();
    expect(validateResponseSchemaDraft({ ...draft({}), enabled: false })).toBeNull();
    expect(validateResponseSchemaDraft(draft({ name: ' ', schemaText: '{}' }))).toMatchObject({ field: 'name' });
    expect(validateResponseSchemaDraft(draft({ name: 'bad name', schemaText: '{}' }))).toMatchObject({ field: 'name' });
    expect(validateResponseSchemaDraft(draft({ name: 'x'.repeat(65), schemaText: '{}' }))).toMatchObject({ field: 'name' });
    expect(validateResponseSchemaDraft(draft({ name: 'ok', schemaText: '' }))).toMatchObject({ field: 'schema' });
    expect(validateResponseSchemaDraft(draft({ name: 'ok', schemaText: '{' })).message).toMatch(/not valid JSON/);
    expect(validateResponseSchemaDraft(draft({ name: 'ok', schemaText: '[1]' })).message).toMatch(/JSON object/);
    expect(validateResponseSchemaDraft(draft({ name: 'ok', schemaText: JSON.stringify({ text: 'x'.repeat(70000) }) })).message)
      .toMatch(/64 KiB/);
    expect(validateResponseSchemaDraft(draft({ name: 'my_schema-1', schemaText: '{"type":"object"}' }))).toBeNull();
  });

  it('sends the schema, clears it, or sends nothing', () => {
    const valid = draft({ name: 'classification', schemaText: JSON.stringify(schema), strict: false });
    expect(buildResponseSchemaFields(valid, null, false)).toEqual({
      responseSchema: { name: 'classification', schema, strict: false },
    });
    // untouched section, CLI agent, unchanged schema, invalid draft: nothing is sent
    expect(buildResponseSchemaFields(undefined, { name: 'classification', schema, strict: true }, false)).toEqual({});
    expect(buildResponseSchemaFields(valid, null, true)).toEqual({});
    expect(buildResponseSchemaFields(
      draft({ name: 'classification', schemaText: JSON.stringify(schema), strict: true }),
      { name: 'classification', schema, strict: true },
      false,
    )).toEqual({});
    expect(buildResponseSchemaFields(draft({ name: 'ok', schemaText: '{' }), null, false)).toEqual({});
    // switched off: clear when something is stored, nothing when it is not
    const off = { ...valid, enabled: false };
    expect(buildResponseSchemaFields(off, { name: 'classification', schema, strict: true }, false)).toEqual({ clearResponseSchema: true });
    expect(buildResponseSchemaFields(off, null, false)).toEqual({});
  });
});

describe('AgentsTab response schema', () => {
  const originalFetch = global.fetch;

  afterEach(() => {
    global.fetch = originalFetch;
    sessionStorage.clear();
    vi.restoreAllMocks();
  });

  function mockFetch(agent: Record<string, unknown>, onSave: (body: any) => void) {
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
      if (method === 'GET' && url.endsWith('/api/admin/agent-providers')) {
        return jsonResponse([
          { name: 'openrouter', models: [{ id: 'openai/gpt-4o-mini', name: 'GPT-4o mini', supportedParameters: [] }] },
        ]);
      }
      if (method === 'GET' && url.includes('/api/admin/')) return jsonResponse([]);
      if (method === 'PUT' && url.endsWith('/api/admin/agents/agent-1')) {
        const body = JSON.parse(String(init?.body));
        onSave(body);
        return jsonResponse({ ...agent, ...body });
      }
      throw new Error(`Unexpected fetch call: ${method} ${url}`);
    });
  }

  function renderTab(agent: Record<string, unknown>) {
    return render(
      <AuthProvider>
        <AgentsTab
          agents={[agent] as never}
          onAgentsChange={() => undefined}
          users={[]}
          tools={[]}
          onToolsChange={() => undefined}
          modules={[]}
          ragCollections={[]}
          onNotice={() => undefined}
          onError={() => undefined}
        />
      </AuthProvider>
    );
  }

  async function openEditor() {
    fireEvent.click(await screen.findByRole('button', { name: /edit/i }));
    return screen.findByText('Response schema');
  }

  it('sends neither responseSchema nor clearResponseSchema when the section was never opened', async () => {
    const saves: any[] = [];
    global.fetch = mockFetch(agentWithSchema, (body) => saves.push(body)) as unknown as typeof fetch;

    renderTab(agentWithSchema);
    fireEvent.click(await screen.findByRole('button', { name: /edit/i }));
    fireEvent.click(await screen.findByRole('button', { name: /Save agent$/i }));

    await waitFor(() => expect(saves).toHaveLength(1));
    expect('responseSchema' in saves[0]).toBe(false);
    expect('clearResponseSchema' in saves[0]).toBe(false);
  });

  it('adds a schema to a free-text agent with the name, the parsed document and the strict flag', async () => {
    const saves: any[] = [];
    global.fetch = mockFetch(baseAgent, (body) => saves.push(body)) as unknown as typeof fetch;

    renderTab(baseAgent);
    fireEvent.click(await openEditor());
    fireEvent.click(await screen.findByRole('switch', { name: 'Structured answer' }));
    fireEvent.change(await screen.findByLabelText('Schema name'), { target: { value: 'classification' } });
    fireEvent.change(screen.getByLabelText('JSON Schema'), { target: { value: JSON.stringify(schema) } });
    fireEvent.click(screen.getByRole('switch', { name: 'Enforce strictly' }));
    fireEvent.click(screen.getByRole('button', { name: /Save agent$/i }));

    await waitFor(() => expect(saves).toHaveLength(1));
    expect(saves[0].responseSchema).toEqual({ name: 'classification', schema, strict: false });
    expect('clearResponseSchema' in saves[0]).toBe(false);
  });

  it('explains invalid JSON next to the field and keeps Save off until it parses', async () => {
    const saves: any[] = [];
    global.fetch = mockFetch(baseAgent, (body) => saves.push(body)) as unknown as typeof fetch;

    renderTab(baseAgent);
    fireEvent.click(await openEditor());
    fireEvent.click(await screen.findByRole('switch', { name: 'Structured answer' }));
    fireEvent.change(await screen.findByLabelText('Schema name'), { target: { value: 'classification' } });
    fireEvent.change(screen.getByLabelText('JSON Schema'), { target: { value: '{ "type": ' } });

    // Once next to the field and once as the reason beside the disabled Save button.
    expect(await screen.findAllByText(/The schema is not valid JSON/)).toHaveLength(2);
    const save = screen.getByRole('button', { name: /Save agent$/i }) as HTMLButtonElement;
    expect(save.disabled).toBe(true);

    fireEvent.change(screen.getByLabelText('JSON Schema'), { target: { value: '[1]' } });
    expect((await screen.findAllByText(/must be a JSON object/)).length).toBeGreaterThan(0);

    fireEvent.change(screen.getByLabelText('JSON Schema'), { target: { value: '{ "type": "object" }' } });
    await waitFor(() => expect(save.disabled).toBe(false));
    expect(saves).toHaveLength(0);
  });

  it('loads the stored schema and sends nothing when it is saved unchanged', async () => {
    const saves: any[] = [];
    global.fetch = mockFetch(agentWithSchema, (body) => saves.push(body)) as unknown as typeof fetch;

    renderTab(agentWithSchema);
    fireEvent.click(await openEditor());
    expect(((await screen.findByLabelText('Schema name')) as HTMLInputElement).value).toBe('classification');
    expect(JSON.parse((screen.getByLabelText('JSON Schema') as HTMLTextAreaElement).value)).toEqual(schema);

    fireEvent.click(screen.getByRole('button', { name: /Save agent$/i }));
    await waitFor(() => expect(saves).toHaveLength(1));
    expect('responseSchema' in saves[0]).toBe(false);
    expect('clearResponseSchema' in saves[0]).toBe(false);
  });

  it('asks to clear the stored schema when the structured answer is switched off', async () => {
    const saves: any[] = [];
    global.fetch = mockFetch(agentWithSchema, (body) => saves.push(body)) as unknown as typeof fetch;

    renderTab(agentWithSchema);
    fireEvent.click(await openEditor());
    fireEvent.click(await screen.findByRole('switch', { name: 'Structured answer' }));
    fireEvent.click(screen.getByRole('button', { name: /Save agent$/i }));

    await waitFor(() => expect(saves).toHaveLength(1));
    expect(saves[0].clearResponseSchema).toBe(true);
    expect('responseSchema' in saves[0]).toBe(false);
  });

  it('does not offer a response schema for a CLI agent', async () => {
    const cliAgent = { ...baseAgent, executionKind: 'claude-code', executionProfileId: 'p', providerConnectionId: 'c' };
    global.fetch = mockFetch(cliAgent, () => undefined) as unknown as typeof fetch;

    renderTab(cliAgent);
    fireEvent.click(await screen.findByRole('button', { name: /edit/i }));
    await screen.findByRole('heading', { name: 'Identity and model' });
    expect(screen.queryByText('Response schema')).toBeNull();
  });
});
