import React from 'react';
import { fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { LariThemeProvider } from '../../../../dist/design-system/theme/index.js';

const mocks = vi.hoisted(() => ({
  apiFetch: vi.fn(),
  profile: null as null | { roles: string[]; permissions: string[] },
}));

vi.mock('../../../../dist/app/AuthContext.js', () => ({
  useAuth: () => ({ apiFetch: mocks.apiFetch, refreshProfile: vi.fn(), profile: mocks.profile }),
}));

// The Status view is what a person without lari.system.configure falls back to; it is not under test here.
vi.mock('../../../../dist/features/admin-status/SystemStatusPanel.js', () => ({
  SystemStatusPanel: () => <div>Status view</div>,
  default: () => <div>Status view</div>,
}));

import { ImageInputSettingsCard } from '../../../../dist/features/admin-settings/ImageInputSettingsCard.js';
import { AdminPageContent } from '../../../../dist/pages/AdminPage/AdminPageContent.js';

function jsonResponse(body: unknown, status = 200) {
  return { ok: status >= 200 && status < 300, status, headers: new Headers(), json: async () => body } as Response;
}

const PATH = '/api/admin/image-input-settings';
const modules = [
  { name: 'openai', displayName: 'OpenAI', category: 'ModelProvider', isEnabled: true },
] as never;

function renderCard() {
  const props = { modules, onNotice: vi.fn(), onError: vi.fn() };
  render(<LariThemeProvider><ImageInputSettingsCard {...props} /></LariThemeProvider>);
  return props;
}

const putCall = () => mocks.apiFetch.mock.calls.find(([, init]) => init?.method === 'PUT');
const radio = (name: RegExp) => screen.getByRole('radio', { name });

describe('ImageInputSettingsCard', () => {
  beforeEach(() => {
    mocks.apiFetch.mockReset();
    mocks.profile = null;
  });

  it('loads the stored mode and shows the three options with their descriptions', async () => {
    mocks.apiFetch.mockResolvedValue(jsonResponse({ mode: 'ToolOnly', visionClientName: null, visionModelId: 'gpt-vision' }));
    renderCard();

    await waitFor(() => expect(radio(/Let the agent decide/)).toBeChecked());
    expect(mocks.apiFetch.mock.calls[0][0]).toBe(PATH);
    expect(radio(/Send the image to the chat model/)).not.toBeChecked();
    expect(radio(/Describe the image automatically with a vision model and inject the text/)).not.toBeChecked();
    expect(screen.getByText(/calls the analyze_image tool only if it needs to see it/)).toBeInTheDocument();
    expect(screen.getByLabelText('Vision model')).toHaveValue('gpt-vision');
  });

  it('hides the vision fields and the privacy note in the native mode', async () => {
    mocks.apiFetch.mockResolvedValue(jsonResponse({ mode: 'Native', visionClientName: null, visionModelId: null }));
    renderCard();

    await waitFor(() => expect(radio(/Send the image to the chat model/)).toBeChecked());
    expect(screen.queryByLabelText('Vision model')).toBeNull();
    expect(screen.queryByText(/image goes to the vision provider configured here/)).toBeNull();

    fireEvent.click(radio(/Describe the image automatically/));
    expect(screen.getByLabelText('Vision model')).toBeInTheDocument();
    expect(screen.getByText(/image goes to the vision provider configured here/)).toBeInTheDocument();
  });

  it('saves the chosen mode and vision model, then reports success', async () => {
    mocks.apiFetch.mockImplementation(async (_path: string, init?: RequestInit) => (
      init?.method === 'PUT'
        ? jsonResponse(JSON.parse(String(init.body)))
        : jsonResponse({ mode: 'Native', visionClientName: null, visionModelId: null })
    ));
    const props = renderCard();
    await waitFor(() => expect(radio(/Send the image to the chat model/)).toBeChecked());

    fireEvent.click(radio(/Describe the image automatically/));
    fireEvent.change(screen.getByLabelText('Vision model'), { target: { value: ' gpt-4o ' } });
    fireEvent.click(screen.getByRole('button', { name: 'Save' }));

    await waitFor(() => expect(props.onNotice).toHaveBeenCalledWith('Image settings saved.'));
    expect(putCall()?.[0]).toBe(PATH);
    expect(JSON.parse(String(putCall()?.[1].body))).toEqual({ mode: 'DescribeOnAttach', visionClientName: null, visionModelId: 'gpt-4o' });
    expect(screen.queryByRole('button', { name: 'Save' })).toBeNull();
  });

  it('offers the chat models of the chosen vision client, keeping room for another name', async () => {
    mocks.apiFetch.mockImplementation(async (path: string) => (
      path.includes('/model-options')
        ? jsonResponse({ available: true, models: [{ id: 'gpt-vision', name: 'GPT Vision' }] })
        : jsonResponse({ mode: 'DescribeOnAttach', visionClientName: 'openai', visionModelId: 'gpt-vision' })
    ));
    renderCard();

    expect(await screen.findByText('GPT Vision (gpt-vision)')).toBeInTheDocument();
    expect(mocks.apiFetch.mock.calls.map(([path]) => path)).toContain('/api/admin/modules/openai/model-options?kind=chat');
  });

  it('drops the vision fields from the request when the native mode is chosen', async () => {
    mocks.apiFetch.mockImplementation(async (_path: string, init?: RequestInit) => (
      init?.method === 'PUT'
        ? jsonResponse(JSON.parse(String(init.body)))
        : jsonResponse({ mode: 'DescribeOnAttach', visionClientName: 'openai', visionModelId: 'gpt-4o' })
    ));
    renderCard();
    await waitFor(() => expect(radio(/Describe the image automatically/)).toBeChecked());

    fireEvent.click(radio(/Send the image to the chat model/));
    fireEvent.click(screen.getByRole('button', { name: 'Save' }));

    await waitFor(() => expect(putCall()).toBeDefined());
    expect(JSON.parse(String(putCall()?.[1].body))).toEqual({ mode: 'Native', visionClientName: null, visionModelId: null });
  });

  it('shows the validation message of a rejected save and does not report success', async () => {
    mocks.apiFetch.mockImplementation(async (_path: string, init?: RequestInit) => (
      init?.method === 'PUT'
        ? jsonResponse({ error: 'invalid_image_input_settings', message: 'visionClientName and visionModelId must be at most 128 characters.' }, 400)
        : jsonResponse({ mode: 'Native', visionClientName: null, visionModelId: null })
    ));
    const props = renderCard();
    await waitFor(() => expect(radio(/Send the image to the chat model/)).toBeChecked());

    fireEvent.click(radio(/Let the agent decide/));
    fireEvent.click(screen.getByRole('button', { name: 'Save' }));

    const alert = await screen.findByRole('alert');
    expect(within(alert).getByText(/must be at most 128 characters/)).toBeInTheDocument();
    expect(props.onNotice).not.toHaveBeenCalled();
    expect(screen.getByRole('button', { name: 'Save' })).toBeEnabled();
  });

  it('shows the save bar only after a change, and discards it', async () => {
    mocks.apiFetch.mockResolvedValue(jsonResponse({ mode: 'Native' }));
    renderCard();
    await waitFor(() => expect(radio(/Send the image to the chat model/)).toBeChecked());
    expect(screen.queryByRole('button', { name: 'Save' })).toBeNull();

    fireEvent.click(radio(/Let the agent decide/));
    fireEvent.click(screen.getByRole('button', { name: 'Discard changes' }));
    expect(radio(/Send the image to the chat model/)).toBeChecked();
    expect(screen.queryByRole('button', { name: 'Save' })).toBeNull();
  });

  it('shows a load failure', async () => {
    mocks.apiFetch.mockResolvedValue(jsonResponse({ message: 'Administrator access is required.' }, 403));
    renderCard();

    expect(await screen.findByText('Administrator access is required.')).toBeInTheDocument();
  });
});

describe('Images tab of System', () => {
  const noop = () => undefined;
  function renderContent() {
    render(
      <LariThemeProvider>
        <AdminPageContent
          tab="settings"
          systemSubTab="images"
          settings={{ tenantId: 'default' } as never}
          users={[]}
          agents={[]}
          tools={[]}
          budgets={[]}
          budgetProgressRefreshKey={0}
          ragCollections={[]}
          modules={[]}
          canManageTenants={false}
          onSettingsChange={noop}
          onUsersChange={noop}
          onAgentsChange={noop}
          onToolsChange={noop}
          onBudgetsChange={noop}
          onModulesChange={noop}
          onNotice={noop}
          onError={noop}
          onNavigateSystemSubTab={noop}
        />
      </LariThemeProvider>,
    );
  }

  beforeEach(() => {
    mocks.apiFetch.mockReset();
    mocks.apiFetch.mockResolvedValue(jsonResponse({ mode: 'Native', visionClientName: null, visionModelId: null }));
  });

  it('is offered, and loads the settings, to a person who holds lari.system.configure', async () => {
    mocks.profile = { roles: [], permissions: ['lari.system.configure'] };
    renderContent();

    expect(await screen.findByText('Images attached to messages')).toBeInTheDocument();
    expect(screen.getAllByRole('tab').map((tab) => tab.textContent?.trim())).toContain('Images');
  });

  it('is hidden, and never requested, without lari.system.configure', async () => {
    mocks.profile = { roles: [], permissions: ['lari.status.view'] };
    renderContent();

    expect(await screen.findByText('Status view')).toBeInTheDocument();
    expect(screen.queryAllByRole('tab').map((tab) => tab.textContent?.trim())).not.toContain('Images');
    expect(screen.queryByText('Images attached to messages')).toBeNull();
    expect(mocks.apiFetch).not.toHaveBeenCalledWith(PATH, expect.anything());
  });
});
