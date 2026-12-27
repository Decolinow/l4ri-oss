import React from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { act, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { AuthProvider } from '../../../../dist/app/AuthContext.js';
import SystemStatusPanel from '../../../../dist/features/admin-status/SystemStatusPanel.js';
import type {
  AdminAgent,
  AdminBudget,
  ModuleParameterDefinition,
  ModuleStatus,
  RagCollection,
  UserAccessProfile,
} from '../../../../dist/types/index.js';

function jsonResponse(body: unknown, ok = true) {
  return {
    ok,
    json: async () => body,
  } as Response;
}

const module1: ModuleStatus = {
  name: 'openrouter',
  displayName: 'OpenRouter',
  category: 'ModelProvider',
  requiredCategory: null,
  isCore: false,
  description: null,
  isEnabled: false,
  updatedAt: '2026-01-01T00:00:00Z',
  updatedBy: 'system',
};

describe('SystemStatusPanel', () => {
  const originalFetch = global.fetch;

  afterEach(() => {
    global.fetch = originalFetch;
    sessionStorage.clear();
    vi.restoreAllMocks();
  });

  const parametersResponse = {
    name: 'openrouter',
    displayName: 'OpenRouter',
    parameters: [
      {
        name: 'ApiKey',
        displayName: 'API Key',
        description: 'Your OpenRouter API key',
        isRequired: true,
        isSecret: true,
        defaultValue: null,
        value: '****',
        updatedAt: '2026-01-01T00:00:00Z',
        updatedBy: 'admin-1',
      },
      {
        name: 'Model',
        displayName: 'Model',
        description: 'Default model identifier',
        isRequired: false,
        isSecret: false,
        defaultValue: 'openrouter/free',
        value: null,
        updatedAt: null,
        updatedBy: null,
      },
    ],
  };

  function mockFetch(
    record: (method: string, url: string, body?: unknown) => void = () => undefined,
    paramsResponse?: unknown,
    activeVectorStoreResponse: unknown = { active: null, candidates: [] }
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

      if (method === 'GET' && url.endsWith('/api/admin/integrations/api-tools')) return jsonResponse([]);
      if (method === 'GET' && url.endsWith('/api/admin/integrations/mcp-servers')) return jsonResponse([]);
      if (method === 'GET' && url.endsWith('/api/admin/placeholders')) return jsonResponse([]);
      if (method === 'GET' && url.endsWith('/api/admin/modules/active-vector-store')) {
        return jsonResponse(activeVectorStoreResponse);
      }
      if (method === 'PUT' && url.endsWith('/api/admin/modules/active-vector-store')) {
        const body = JSON.parse(String(init?.body));
        record(method, url, body);
        return jsonResponse(null);
      }
      if (method === 'GET' && url.includes('/api/admin/modules/') && url.endsWith('/parameters')) {
        return jsonResponse(paramsResponse ?? parametersResponse);
      }
      if (method === 'PUT' && url.includes('/api/admin/modules/') && !url.endsWith('/parameters')) {
        const body = JSON.parse(String(init?.body));
        record(method, url, body);
        return jsonResponse({ ...module1, ...body, updatedBy: 'admin-1' });
      }

      throw new Error(`Unexpected fetch call: ${method} ${url}`);
    });
  }

  const baseProps = {
    agents: [] as AdminAgent[],
    budgets: [] as AdminBudget[],
    modules: [module1] as ModuleStatus[],
    ragCollections: [] as RagCollection[],
    users: [] as UserAccessProfile[],
    onModulesChange: vi.fn() as (modules: ModuleStatus[]) => void,
  };

  it('lists wired integration modules from props', async () => {
    global.fetch = mockFetch() as unknown as typeof fetch;

    render(
      <AuthProvider>
        <SystemStatusPanel view="modules" {...baseProps} onError={() => undefined} />
      </AuthProvider>
    );

    expect(await screen.findByText('OpenRouter')).toBeInTheDocument();
    expect(screen.getByText('Model provider')).toBeInTheDocument();
  });

  it('keeps the modules table fixed within its card without horizontal expansion', async () => {
    global.fetch = mockFetch() as unknown as typeof fetch;

    const { container } = render(
      <AuthProvider>
        <SystemStatusPanel view="modules" {...baseProps} onError={() => undefined} />
      </AuthProvider>
    );

    await screen.findByText('OpenRouter');
    const table = container.querySelector('.ant-table-content table, .ant-table-body table') as HTMLElement;
    expect(table.style.tableLayout).toBe('fixed');
    expect(table.style.width).not.toBe('max-content');
  });

  it('renders a Channels-category module with its category label', async () => {
    global.fetch = mockFetch() as unknown as typeof fetch;

    const whatsapp: ModuleStatus = {
      name: 'whatsapp',
      displayName: 'WhatsApp',
      category: 'Channels',
      requiredCategory: null,
      isCore: false,
      description: null,
      isEnabled: false,
      updatedAt: '2026-01-01T00:00:00Z',
      updatedBy: 'system',
    };

    render(
      <AuthProvider>
        <SystemStatusPanel view="modules"
          {...baseProps}
          modules={[whatsapp]}
          onError={() => undefined}
        />
      </AuthProvider>
    );

    expect(await screen.findByText('WhatsApp')).toBeInTheDocument();
    expect(screen.getByText('Channels')).toBeInTheDocument();
  });

  it('renders a Social-category module with its category label', async () => {
    global.fetch = mockFetch() as unknown as typeof fetch;

    const meta: ModuleStatus = {
      name: 'meta',
      displayName: 'Facebook Page',
      category: 'Social',
      requiredCategory: null,
      isCore: false,
      description: null,
      isEnabled: false,
      updatedAt: '2026-01-01T00:00:00Z',
      updatedBy: 'system',
    };

    render(
      <AuthProvider>
        <SystemStatusPanel view="modules"
          {...baseProps}
          modules={[meta]}
          onError={() => undefined}
        />
      </AuthProvider>
    );

    expect(await screen.findByText('Facebook Page')).toBeInTheDocument();
    expect(screen.getByText('Social')).toBeInTheDocument();
  });

  it('renders a Storage-category module with its category label', async () => {
    global.fetch = mockFetch() as unknown as typeof fetch;

    const storageLocal: ModuleStatus = {
      name: 'storage-local',
      displayName: 'Local Disk',
      category: 'Storage',
      requiredCategory: null,
      isCore: false,
      description: null,
      isEnabled: false,
      updatedAt: '2026-01-01T00:00:00Z',
      updatedBy: 'system',
    };

    render(
      <AuthProvider>
        <SystemStatusPanel view="modules"
          {...baseProps}
          modules={[storageLocal]}
          onError={() => undefined}
        />
      </AuthProvider>
    );

    expect(await screen.findByText('Local Disk')).toBeInTheDocument();
    expect(screen.getByText('Storage')).toBeInTheDocument();
  });

  it('toggles a module on for the current tenant', async () => {
    const calls: Array<{ method: string; url: string; body?: unknown }> = [];
    global.fetch = mockFetch(
      (method, url, body) => calls.push({ method, url, body })
    ) as unknown as typeof fetch;

    const onModulesChange = vi.fn();

    render(
      <AuthProvider>
        <SystemStatusPanel view="modules"
          {...baseProps}
          onModulesChange={onModulesChange}
          onError={() => undefined}
        />
      </AuthProvider>
    );

    const toggle = await screen.findByRole('switch', { name: /Enable OpenRouter/i });
    expect(toggle).not.toBeChecked();

    await act(async () => {
      fireEvent.click(toggle);
    });

    await waitFor(() => expect(calls).toHaveLength(1));
    expect(calls[0].method).toBe('PUT');
    expect(calls[0].url).toContain('/api/admin/modules/openrouter');
    expect(calls[0].body).toEqual({ isEnabled: true });
    expect(onModulesChange).toHaveBeenCalled();
    const newModules = onModulesChange.mock.calls[0][0] as ModuleStatus[];
    const updated = newModules.find((m) => m.name === 'openrouter');
    expect(updated?.isEnabled).toBe(true);
  });

  it('opens a parameter modal when Configure is clicked', async () => {
    const onModulesChange = vi.fn();
    global.fetch = mockFetch() as unknown as typeof fetch;

    render(
      <AuthProvider>
        <SystemStatusPanel view="modules"
          {...baseProps}
          onModulesChange={onModulesChange}
          onError={() => undefined}
        />
      </AuthProvider>
    );

    await screen.findByText('OpenRouter');
    fireEvent.click(screen.getByRole('button', { name: /Configure/i }));

    expect(await screen.findByText('Configure OpenRouter')).toBeInTheDocument();
    expect(await screen.findByText('API Key')).toBeInTheDocument();
    expect(screen.getByText('Model')).toBeInTheDocument();
    // One tag per field: a required secret says Required, not Secret as well.
    expect(screen.getByText('Required')).toBeInTheDocument();
    expect(screen.queryByText('Secret')).not.toBeInTheDocument();
  });

  it('uses provider-friendly input types and locks host-managed parameters', async () => {
    global.fetch = mockFetch(
      () => undefined,
      {
        name: 'openrouter',
        displayName: 'OpenRouter',
        parameters: [
          {
            name: 'ApiKey',
            displayName: 'API Key',
            description: 'Provider secret',
            isRequired: true,
            isSecret: true,
            defaultValue: null,
            value: '****',
            updatedAt: null,
            updatedBy: null,
            isHostPinned: true,
          },
          {
            name: 'TimeoutSeconds',
            displayName: 'Timeout',
            description: 'Request timeout',
            isRequired: true,
            isSecret: false,
            defaultValue: '180',
            value: '180',
            updatedAt: null,
            updatedBy: null,
            isHostPinned: false,
          },
        ],
      }
    ) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <SystemStatusPanel view="modules" {...baseProps} onError={() => undefined} />
      </AuthProvider>
    );

    await screen.findByText('OpenRouter');
    fireEvent.click(screen.getByRole('button', { name: /Configure/i }));
    await screen.findByText('Configure OpenRouter');

    // The modal title is shown before the parameters have loaded, so wait for the fields themselves.
    const apiKey = await screen.findByLabelText('API Key');
    const timeout = (await screen.findByLabelText('Timeout')) as HTMLInputElement;
    expect(apiKey.tagName).toBe('OUTPUT');
    expect(apiKey).toHaveTextContent('Set (hidden)');
    expect(timeout.type).toBe('number');
    expect(timeout).toBeRequired();
  });

  it('locks a module whose parameters are all host-managed and hides Save', async () => {
    const calls: Array<{ method: string; url: string; body?: unknown }> = [];
    global.fetch = mockFetch(
      (method, url, body) => calls.push({ method, url, body }),
      {
        name: 'aws-s3',
        displayName: 'Amazon S3',
        parameters: [
          {
            name: 'Bucket',
            displayName: 'Bucket',
            description: 'S3 bucket that stores all objects',
            isRequired: true,
            isSecret: false,
            defaultValue: null,
            value: 'operator-bucket',
            updatedAt: null,
            updatedBy: null,
            isHostPinned: true,
          },
          {
            name: 'SecretAccessKey',
            displayName: 'Secret Access Key',
            description: 'AWS secret access key',
            isRequired: false,
            isSecret: true,
            defaultValue: null,
            value: '****',
            updatedAt: null,
            updatedBy: null,
            isHostPinned: true,
          },
        ],
      }
    ) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <SystemStatusPanel view="modules"
          {...baseProps}
          modules={[{ ...module1, name: 'aws-s3', displayName: 'Amazon S3', category: 'Storage' }] as ModuleStatus[]}
          onError={() => undefined}
        />
      </AuthProvider>
    );

    await screen.findByText('Amazon S3');
    fireEvent.click(screen.getByRole('button', { name: /Configure/i }));
    await screen.findByText('Configure Amazon S3');

    expect(await screen.findByText(/managed by the server operator in server configuration/i)).toBeInTheDocument();
    expect(screen.queryByText(/Set organization-specific parameter values/i)).not.toBeInTheDocument();
    // A host-managed value is read-only text, not an input that looks editable; a secret is never shown.
    const bucket = await screen.findByLabelText('Bucket');
    const secret = await screen.findByLabelText('Secret Access Key');
    expect(bucket.tagName).toBe('OUTPUT');
    expect(bucket).toHaveTextContent('operator-bucket');
    expect(secret.tagName).toBe('OUTPUT');
    expect(secret).toHaveTextContent('Set (hidden)');
    expect(screen.queryByPlaceholderText(/enter (secret )?value/i)).not.toBeInTheDocument();
    expect(screen.queryByRole('button', { name: /^Save$/i })).not.toBeInTheDocument();

    const closeButtons = screen.getAllByRole('button', { name: /^Close$/i });
    fireEvent.click(closeButtons[closeButtons.length - 1]);

    await waitFor(() => {
      expect(screen.queryByText('Configure Amazon S3')).not.toBeInTheDocument();
    });
    expect(calls.filter((c) => c.method === 'PUT')).toHaveLength(0);
  });

  it('saves changed parameters from the modal', async () => {
    const calls: Array<{ method: string; url: string; body?: unknown }> = [];
    const onModulesChange = vi.fn();
    global.fetch = mockFetch(
      (method, url, body) => calls.push({ method, url, body })
    ) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <SystemStatusPanel view="modules"
          {...baseProps}
          onModulesChange={onModulesChange}
          onError={() => undefined}
        />
      </AuthProvider>
    );

    await screen.findByText('OpenRouter');
    fireEvent.click(screen.getByRole('button', { name: /Configure/i }));
    await screen.findByText('Configure OpenRouter');

    const modelInput = (await screen.findByLabelText('Model')) as HTMLInputElement;
    fireEvent.change(modelInput, { target: { value: 'openrouter/gpt-4' } });

    await act(async () => {
      fireEvent.click(screen.getByRole('button', { name: /Save module settings/i }));
    });

    await waitFor(() => expect(calls.length).toBeGreaterThanOrEqual(1));
    const putCall = calls.find((c) => c.method === 'PUT');
    expect(putCall).toBeDefined();
    expect(putCall!.url).toContain('/parameters/Model');
    expect(putCall!.body).toEqual({ value: 'openrouter/gpt-4' });
  });

  it('reads the module list again after saving, so Needs configuration clears without a page reload', async () => {
    const onModulesChange = vi.fn();
    const base = mockFetch() as unknown as typeof fetch;
    let listReads = 0;
    global.fetch = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = typeof input === 'string' ? input : input.toString();
      if ((init?.method || 'GET') === 'GET' && url.endsWith('/api/admin/modules')) {
        listReads += 1;
        return jsonResponse([{ ...module1, missingRequiredParameters: [] }]);
      }
      return base(input, init);
    }) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <SystemStatusPanel view="modules"
          {...baseProps}
          modules={[{ ...module1, missingRequiredParameters: ['ApiKey'] } as ModuleStatus]}
          onModulesChange={onModulesChange}
          onError={() => undefined}
        />
      </AuthProvider>
    );

    await screen.findByText('API key missing');
    fireEvent.click(screen.getByRole('button', { name: /Configure/i }));
    await screen.findByText('Configure OpenRouter');
    const apiKey = (await screen.findByLabelText('API Key')) as HTMLInputElement;
    fireEvent.change(apiKey, { target: { value: 'sk-test-not-real' } });

    await act(async () => {
      fireEvent.click(screen.getByRole('button', { name: /Save module settings/i }));
    });

    await waitFor(() => expect(listReads).toBe(1));
    await waitFor(() => expect(onModulesChange).toHaveBeenCalledWith([
      expect.objectContaining({ name: 'openrouter', missingRequiredParameters: [] }),
    ]));
  });

  it('closes the parameter modal on Cancel without saving', async () => {
    const calls: Array<{ method: string; url: string; body?: unknown }> = [];
    const onModulesChange = vi.fn();
    global.fetch = mockFetch(
      (method, url, body) => calls.push({ method, url, body })
    ) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <SystemStatusPanel view="modules"
          {...baseProps}
          onModulesChange={onModulesChange}
          onError={() => undefined}
        />
      </AuthProvider>
    );

    await screen.findByText('OpenRouter');
    fireEvent.click(screen.getByRole('button', { name: /Configure/i }));
    await screen.findByText('Configure OpenRouter');

    fireEvent.click(screen.getByRole('button', { name: /Cancel/i }));

    await waitFor(() => {
      expect(screen.queryByText('Configure OpenRouter')).not.toBeInTheDocument();
    });
    expect(calls.filter((c) => c.method === 'PUT')).toHaveLength(0);
  });

  it('shows empty state for modules with no parameters', async () => {
    const onModulesChange = vi.fn();
    global.fetch = mockFetch(
      () => undefined,
      { name: 'openrouter', displayName: 'OpenRouter', parameters: [] }
    ) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <SystemStatusPanel view="modules"
          {...baseProps}
          onModulesChange={onModulesChange}
          onError={() => undefined}
        />
      </AuthProvider>
    );

    await screen.findByText('OpenRouter');
    fireEvent.click(screen.getByRole('button', { name: /Configure/i }));

    expect(await screen.findByText('This module has no configurable parameters.')).toBeInTheDocument();
  });

  it('shows and updates the active vector store when more than one is enabled', async () => {
    const calls: Array<{ method: string; url: string; body?: unknown }> = [];
    global.fetch = mockFetch(
      (method, url, body) => calls.push({ method, url, body }),
      undefined,
      {
        active: 'qdrant',
        candidates: [
          { name: 'qdrant', displayName: 'Qdrant' },
          { name: 'pinecone', displayName: 'Pinecone' },
        ],
      }
    ) as unknown as typeof fetch;

    const qdrant: ModuleStatus = {
      name: 'qdrant',
      displayName: 'Qdrant',
      category: 'VectorStorage',
      requiredCategory: null,
      isCore: false,
      description: null,
      isEnabled: true,
      updatedAt: '2026-01-01T00:00:00Z',
      updatedBy: 'system',
    };
    const pinecone: ModuleStatus = {
      name: 'pinecone',
      displayName: 'Pinecone',
      category: 'VectorStorage',
      requiredCategory: null,
      isCore: false,
      description: null,
      isEnabled: true,
      updatedAt: '2026-01-01T00:00:00Z',
      updatedBy: 'system',
    };

    render(
      <AuthProvider>
        <SystemStatusPanel view="modules"
          {...baseProps}
          modules={[module1, qdrant, pinecone]}
          onError={() => undefined}
        />
      </AuthProvider>
    );

    const select = await screen.findByRole('combobox', { name: 'Active vector store:' });
    expect(screen.getAllByText('Qdrant')[0]).toBeInTheDocument();

    fireEvent.mouseDown(select);
    const option = await screen.findByText('Pinecone', { selector: '.ant-select-item-option-content' });
    fireEvent.click(option);

    await waitFor(() => expect(calls).toHaveLength(1));
    expect(calls[0].method).toBe('PUT');
    expect(calls[0].url).toContain('/api/admin/modules/active-vector-store');
    expect(calls[0].body).toEqual({ moduleName: 'pinecone' });
  });

  it('hides the active vector store selector when only one VectorStorage module is enabled', async () => {
    global.fetch = mockFetch(() => undefined, undefined, {
      active: 'qdrant',
      candidates: [{ name: 'qdrant', displayName: 'Qdrant' }],
    }) as unknown as typeof fetch;

    const qdrant: ModuleStatus = {
      name: 'qdrant',
      displayName: 'Qdrant',
      category: 'VectorStorage',
      requiredCategory: null,
      isCore: false,
      description: null,
      isEnabled: true,
      updatedAt: '2026-01-01T00:00:00Z',
      updatedBy: 'system',
    };

    render(
      <AuthProvider>
        <SystemStatusPanel view="modules" {...baseProps} modules={[module1, qdrant]} onError={() => undefined} />
      </AuthProvider>
    );

    await screen.findByText('Qdrant');
    expect(screen.queryByLabelText('Active vector store:')).not.toBeInTheDocument();
  });
  describe('typed module parameters', () => {
    const anthropicParameters = {
      name: 'anthropic',
      displayName: 'Anthropic',
      parameters: [
        {
          name: 'Model', displayName: 'Default model', description: 'Default model for this provider.', isRequired: true,
          isSecret: false, defaultValue: null, value: null, updatedAt: null, updatedBy: null, isHostPinned: false,
          type: 'enum', optionsSource: 'model-catalog', allowCustomValue: true,
        },
        {
          name: 'PromptCaching', displayName: 'Prompt caching', description: 'Cache prompt prefixes.', isRequired: false,
          isSecret: false, defaultValue: 'false', value: 'false', updatedAt: null, updatedBy: null, isHostPinned: false,
          type: 'bool',
        },
        {
          name: 'MaxRetries', displayName: 'Max retries', description: 'Retries of a transient failure.', isRequired: false,
          isSecret: false, defaultValue: '2', value: '2', updatedAt: null, updatedBy: null, isHostPinned: false,
          type: 'int', min: 0, max: 5,
        },
      ],
    };

    function typedFetch(options: unknown, calls: Array<{ method: string; url: string; body?: unknown }>) {
      const base = mockFetch((method, url, body) => calls.push({ method, url, body }), anthropicParameters);
      return vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
        const url = typeof input === 'string' ? input : input.toString();
        if ((init?.method || 'GET') === 'GET' && url.endsWith('/model-options')) {
          calls.push({ method: 'GET', url });
          return jsonResponse(options);
        }
        if ((init?.method || 'GET') === 'PUT' && url.includes('/parameters/')) {
          calls.push({ method: 'PUT', url, body: JSON.parse(String(init?.body)) });
          return jsonResponse(null);
        }
        return base(input, init);
      });
    }

    it('offers the provider catalog for the model and renders flags and numbers with typed controls', async () => {
      const calls: Array<{ method: string; url: string; body?: unknown }> = [];
      global.fetch = typedFetch({
        module: 'anthropic',
        available: true,
        error: null,
        models: [{ id: 'claude-sonnet-x', name: 'Claude Sonnet X' }, { id: 'claude-haiku-x', name: 'Claude Haiku X' }],
      }, calls) as unknown as typeof fetch;

      render(
        <AuthProvider>
          <SystemStatusPanel view="modules" {...baseProps} onError={() => undefined} />
        </AuthProvider>
      );

      await screen.findByText('OpenRouter');
      fireEvent.click(screen.getByRole('button', { name: /Configure/i }));
      const model = await screen.findByRole('combobox', { name: 'Default model' });
      await waitFor(() => expect(calls.some((call) => call.url.endsWith('/anthropic/model-options') || call.url.endsWith('/openrouter/model-options'))).toBe(true));

      expect(screen.getByRole('switch', { name: 'Prompt caching' })).toHaveAttribute('aria-checked', 'false');
      expect(screen.getByRole('spinbutton', { name: 'Max retries' })).toHaveValue('2');

      await waitFor(() => expect(model).not.toBeDisabled());
      fireEvent.mouseDown(model);
      await screen.findByRole('option', { name: 'Claude Haiku X (claude-haiku-x)' });
      fireEvent.click(Array.from(document.querySelectorAll('.ant-select-item-option'))
        .find((node) => node.getAttribute('title') === 'Claude Haiku X (claude-haiku-x)')!);
      fireEvent.click(screen.getByRole('switch', { name: 'Prompt caching' }));

      await act(async () => {
        fireEvent.click(screen.getByRole('button', { name: /Save module settings/i }));
      });

      await waitFor(() => expect(calls.filter((call) => call.method === 'PUT')).toHaveLength(2));
      const puts = calls.filter((call) => call.method === 'PUT');
      expect(puts.find((call) => call.url.endsWith('/parameters/Model'))?.body).toEqual({ value: 'claude-haiku-x' });
      expect(puts.find((call) => call.url.endsWith('/parameters/PromptCaching'))?.body).toEqual({ value: 'true' });
    });

    it('asks for the models of the kind a media model field names', async () => {
      const calls: Array<{ method: string; url: string; body?: unknown }> = [];
      const mediaParameters = {
        name: 'openai-media',
        displayName: 'OpenAI media',
        parameters: [
          {
            name: 'Model', displayName: 'Default model', description: null, isRequired: false,
            isSecret: false, defaultValue: null, value: null, updatedAt: null, updatedBy: null, isHostPinned: false,
            type: 'enum', optionsSource: 'model-catalog', allowCustomValue: true,
          },
          {
            name: 'ImageModel', displayName: 'Image model', description: null, isRequired: false,
            isSecret: false, defaultValue: null, value: null, updatedAt: null, updatedBy: null, isHostPinned: false,
            type: 'enum', optionsSource: 'model-catalog', modelKind: 'image', allowCustomValue: true,
          },
        ],
      };
      const base = mockFetch((method, url, body) => calls.push({ method, url, body }), mediaParameters);
      global.fetch = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
        const url = typeof input === 'string' ? input : input.toString();
        if ((init?.method || 'GET') === 'GET' && url.includes('/model-options')) {
          calls.push({ method: 'GET', url });
          return jsonResponse(url.includes('kind=image')
            ? { module: 'openai-media', available: true, error: null, models: [{ id: 'image-x', name: 'Image X' }] }
            : { module: 'openai-media', available: true, error: null, models: [{ id: 'chat-x', name: 'Chat X' }] });
        }
        return base(input, init);
      }) as unknown as typeof fetch;

      render(
        <AuthProvider>
          <SystemStatusPanel view="modules" {...baseProps} onError={() => undefined} />
        </AuthProvider>
      );

      await screen.findByText('OpenRouter');
      fireEvent.click(screen.getByRole('button', { name: /Configure/i }));
      const image = await screen.findByRole('combobox', { name: 'Image model' });
      await waitFor(() => expect(calls.filter((call) => call.url.includes('/model-options')).map((call) => call.url.replace(/^.*\/modules/, '/modules')).sort())
        .toEqual(['/modules/openrouter/model-options', '/modules/openrouter/model-options?kind=image']));

      await waitFor(() => expect(image).not.toBeDisabled());
      fireEvent.mouseDown(image);
      await screen.findByRole('option', { name: 'Image X (image-x)' });
      expect(screen.queryByRole('option', { name: 'Chat X (chat-x)' })).not.toBeInTheDocument();
    });

    it('degrades to free text with a hint when the provider has no catalog yet', async () => {
      const calls: Array<{ method: string; url: string; body?: unknown }> = [];
      global.fetch = typedFetch({ module: 'anthropic', available: false, error: null, models: [] }, calls) as unknown as typeof fetch;

      render(
        <AuthProvider>
          <SystemStatusPanel view="modules" {...baseProps} onError={() => undefined} />
        </AuthProvider>
      );

      await screen.findByText('OpenRouter');
      fireEvent.click(screen.getByRole('button', { name: /Configure/i }));

      expect(await screen.findByText(/model list is not available yet/i)).toBeInTheDocument();
      expect(screen.getByRole('textbox', { name: 'Default model' })).toBeInTheDocument();
    });
  });
});
