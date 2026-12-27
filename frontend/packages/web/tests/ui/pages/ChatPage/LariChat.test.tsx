import React from 'react';
import { fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { beforeEach, expect, test, vi } from 'vitest';
import LariChat from '../../../../dist/pages/ChatPage/LariChat.js';
import { AgentRunEventType } from '../../../../dist/types/index.js';
import { LariLocaleProvider, LariThemeProvider } from '../../../../dist/design-system/theme/index.js';

// LariChat mounts the full chat shell (sidebar + message list + composer)
// and drives multi-step async flows in several tests, genuinely slower than
// Vitest's 5000ms default per-test budget, independent of bugs.
vi.setConfig({ testTimeout: 20000 });

const chatMocks = vi.hoisted(() => ({
  startRun: vi.fn(),
  apiFetch: vi.fn(),
  tenantId: 'default',
  isRunning: false,
  lariError: null as string | null,
}));

vi.mock('../../../../dist/hooks/useLari.js', () => ({
  useLari: () => ({
    isRunning: chatMocks.isRunning,
    error: chatMocks.lariError,
    connectionStatus: 'connected',
    startRun: chatMocks.startRun,
    approveTool: vi.fn(),
    resetRunState: vi.fn(),
    reconnect: vi.fn(),
  }),
}));

vi.mock('../../../../dist/app/AuthContext.js', () => ({
  useAuth: () => ({
    profile: {
      userId: 'user-1',
      tenantId: chatMocks.tenantId,
      userName: 'ada',
      email: 'user@example.com',
      displayName: 'Ada Lovelace',
      roles: ['Administrator'],
      permissions: [],
      authenticationProviders: ['password'],
      isActive: true,
      createdAt: '2026-07-27T10:00:00Z',
      updatedAt: '2026-07-27T10:00:00Z',
    },
    accessToken: 'test-token',
    logout: vi.fn(),
    apiFetch: chatMocks.apiFetch,
  }),
}));

beforeEach(() => {
  chatMocks.tenantId = 'default';
  chatMocks.isRunning = false;
  chatMocks.lariError = null;
  chatMocks.apiFetch.mockReset();
  chatMocks.apiFetch.mockImplementation(async (path: string) => ({
    ok: true,
    json: async () => path === '/api/lari/agents'
      ? [{ id: 'default-agent-id', name: 'Default Agent', description: '', isDefault: true }]
      : [],
  } as Response));

  chatMocks.startRun.mockReset();
  chatMocks.startRun.mockImplementation(async (_request, onEvent) => {
    onEvent({
      type: AgentRunEventType.OutputDeltaProduced,
      message: '\n\nHello! How can I',
      data: '\n\nHello! How can I',
      timestamp: '2026-07-27T14:05:00Z',
      sequence: 3,
      runId: 'run-1',
      tenantId: 'default',
    });
    onEvent({
      type: AgentRunEventType.OutputDeltaProduced,
      message: 'Hello! How can I assist you today?',
      data: 'Hello! How can I assist you today?',
      timestamp: '2026-07-27T14:05:01Z',
      sequence: 4,
      runId: 'run-1',
      tenantId: 'default',
    });
    const toolStarted = {
      type: AgentRunEventType.ToolCallStarted,
      message: 'Tool call started.',
      data: {
        toolCallId: 'tool-call-1',
        toolName: 'get_current_datetime',
        arguments: {},
      },
      timestamp: '2026-07-27T14:04:58Z',
      sequence: 1,
      runId: 'run-1',
      tenantId: 'default',
    };
    onEvent(toolStarted);
    onEvent({ ...toolStarted });
    onEvent({
      type: AgentRunEventType.ToolCallCompleted,
      message: 'Tool call completed.',
      data: {
        toolCallId: 'tool-call-1',
        toolName: 'get_current_datetime',
        result: 'Current local time: 11:05',
        isError: false,
      },
      timestamp: '2026-07-27T14:04:59Z',
      sequence: 2,
      runId: 'run-1',
      tenantId: 'default',
    });
    return {
      runId: 'run-1',
      sessionId: '019fa153-33ce-7f3e-8990-ee92c4f17c1f',
    };
  });
});

test('the starter cards step aside while the person writes their own message', async () => {
  render(<LariChat />);

  expect(await screen.findByText('Explore the framework')).toBeInTheDocument();
  const box = screen.getByRole('textbox', { name: 'Message' });
  fireEvent.change(box, { target: { value: 'Draft a reply to the customer' } });
  expect(screen.queryByText('Explore the framework')).not.toBeInTheDocument();

  fireEvent.change(box, { target: { value: '' } });
  expect(screen.getByText('Explore the framework')).toBeInTheDocument();

  // A chosen card fills the box and keeps the grid, so another card can still be picked.
  fireEvent.click(screen.getByText('Plan an automation'));
  expect(screen.getByText('Explore the framework')).toBeInTheDocument();
});

test('the composer notice for a long text is a plain status line with its own error variant', async () => {
  render(<LariChat />);
  const notice = document.getElementById('composer-notice') as HTMLElement;
  expect(notice).toHaveClass('composer__notice');
  expect(notice).not.toHaveClass('composer__notice--error');
});

test('renders normalized streaming text, message time and user initials', async () => {
  render(<LariChat />);

  fireEvent.change(screen.getByRole('textbox', { name: 'Message' }), {
    target: { value: 'Hi' },
  });
  fireEvent.click(screen.getByRole('button', { name: 'Send message' }));

  const response = await screen.findByText('Hello! How can I assist you today?');
  expect(response.textContent).toBe('Hello! How can I assist you today?');

  const activitySummary = screen.getByText('Used get current datetime');
  expect(activitySummary).toBeInTheDocument();
  expect(screen.queryByText('get_current_datetime')).not.toBeInTheDocument();
  expect(
    activitySummary.compareDocumentPosition(response)
    & Node.DOCUMENT_POSITION_FOLLOWING
  ).toBeTruthy();
  const activityHeader = activitySummary.closest('.ant-collapse-header');
  expect(activityHeader).not.toBeNull();
  fireEvent.click(activityHeader!);
  // The raw tool id stays out of the visible text; opening the group only reveals the readable steps.
  expect(document.querySelector('.ant-collapse-item-active')).not.toBeNull();
  expect(screen.queryByText('get_current_datetime')).not.toBeInTheDocument();

  const userMessage = screen.getByText('Hi').closest('article');
  expect(userMessage?.querySelector('.message__avatar')).toHaveTextContent('AL');

  const assistantMessage = response.closest('article');
  expect(assistantMessage?.querySelector('.message__meta strong'))
    .toHaveTextContent('Default Agent');
  await waitFor(() => {
    expect(assistantMessage?.querySelector('.message__meta span')?.textContent)
      .toMatch(/^\d{2}:\d{2}$/);
  });

  // The mount reads the sessions, the agents, the message limits, the voice settings and the
  // spend status; the finished run refreshes the sessions.
  await waitFor(() => expect(chatMocks.apiFetch).toHaveBeenCalledTimes(6));
  fireEvent.change(screen.getByRole('textbox', { name: 'Message' }), {
    target: { value: 'What about before that?' },
  });
  fireEvent.click(screen.getByRole('button', { name: 'Send message' }));

  await waitFor(() => expect(chatMocks.startRun).toHaveBeenCalledTimes(2));
  expect(chatMocks.startRun.mock.calls[1][0]).toEqual(
    expect.objectContaining({
      sessionId: '019fa153-33ce-7f3e-8990-ee92c4f17c1f',
    })
  );
});

test('renders the agent operational status before an answer delta arrives', async () => {
  chatMocks.startRun.mockImplementation(async (_request, onEvent) => {
    onEvent({
      type: AgentRunEventType.ContextAssemblyStarted,
      message: 'Assembling the conversation context.',
      timestamp: '2026-07-27T14:05:00Z',
      sequence: 1,
      runId: 'run-1',
      tenantId: 'default',
    });
    return { runId: 'run-1', sessionId: 'session-1' };
  });

  render(<LariChat />);
  fireEvent.change(screen.getByRole('textbox', { name: 'Message' }), {
    target: { value: 'Show progress' },
  });
  fireEvent.click(screen.getByRole('button', { name: 'Send message' }));

  expect(await screen.findByText('Assembling the conversation context.')).toBeInTheDocument();
  expect(screen.getByText('Agent activity')).toBeInTheDocument();
});

test('does not expose the built-in orchestrator twice in the agent selector', async () => {
  chatMocks.apiFetch.mockImplementation(async (path: string) => ({
    ok: true,
    json: async () => path === '/api/lari/agents'
      ? [
          { id: 'default-agent-id', name: 'DefaultAgent', description: '', isDefault: true },
          { id: 'support-agent-id', name: 'Support Assistant', description: '', isDefault: false },
        ]
      : [],
  } as Response));

  render(<LariChat />);

  const selector = await screen.findByRole('combobox', { name: 'Choose agent' });
  fireEvent.mouseDown(selector);
  expect(await screen.findByRole('option', { name: /Automatic/ })).toBeInTheDocument();
  expect(screen.getByRole('option', { name: 'Support Assistant' })).toBeInTheDocument();
  // Exactly 2 options: the merged "Automatic" entry and Support Assistant - the
  // built-in orchestrator must not also appear as its own selectable entry.
  expect(screen.getAllByRole('option')).toHaveLength(2);
});

test('restores the session agent when opening a saved conversation', async () => {
  chatMocks.apiFetch.mockImplementation(async (path: string) => {
    if (path === '/api/lari/Sessions') {
      return {
        ok: true,
        json: async () => [{
          id: 'session-1',
          title: 'Support chat',
          defaultAgentId: { value: 'support-agent-id' },
          agentName: 'Support Assistant',
        }],
      } as Response;
    }
    if (path === '/api/lari/agents') {
      return {
        ok: true,
        json: async () => [
          { id: 'default-agent-id', name: 'DefaultAgent', description: '', isDefault: true },
          { id: 'support-agent-id', name: 'Support Assistant', description: '', isDefault: false },
        ],
      } as Response;
    }
    return { ok: true, json: async () => [] } as Response;
  });

  render(<LariChat />);
  fireEvent.click(await screen.findByRole('link', { name: /^Support chat/ }));

  await waitFor(() => {
    const selector = screen.getByRole('combobox', { name: 'Choose agent' });
    expect(selector.closest('.ant-select')).toHaveTextContent('Support Assistant');
  });
});

test('places administration and preferences in the account menu and removes the framework card', async () => {
  const onOpenAdmin = vi.fn();
  const onOpenPreferences = vi.fn();

  render(<LariChat onOpenAdmin={onOpenAdmin} onOpenPreferences={onOpenPreferences} />);
  await waitFor(() => expect(chatMocks.apiFetch).toHaveBeenCalledWith(
    '/api/lari/Sessions',
    expect.objectContaining({ signal: expect.any(AbortSignal) })
  ));

  fireEvent.click(screen.getByRole('button', { name: /Account menu/ }));
  fireEvent.click(await screen.findByText('Administration'));
  expect(onOpenAdmin).toHaveBeenCalledTimes(1);
  fireEvent.click(screen.getByRole('button', { name: /Account menu/ }));
  fireEvent.click(await screen.findByText('Preferences'));
  expect(onOpenPreferences).toHaveBeenCalledTimes(1);
  expect(screen.queryByText('Agent framework for .NET applications')).not.toBeInTheDocument();
  expect(screen.queryByText('Runtime connected')).not.toBeInTheDocument();
});

test('clears the current conversation when the authenticated tenant changes', async () => {
  const { rerender } = render(<LariChat />);
  const messageBox = screen.getByRole('textbox', { name: 'Message' });

  fireEvent.change(messageBox, { target: { value: 'Tenant A secret context' } });
  fireEvent.click(screen.getByRole('button', { name: 'Send message' }));
  expect(await screen.findByText('Tenant A secret context')).toBeInTheDocument();

  chatMocks.tenantId = 'tenant-b';
  rerender(<LariChat />);

  await waitFor(() =>
    expect(screen.queryByText('Tenant A secret context')).not.toBeInTheDocument()
  );
});

test('keeps the latest session history when sessions are switched quickly', async () => {
  let resolveFirst: ((response: Response) => void) | undefined;
  let resolveSecond: ((response: Response) => void) | undefined;
  chatMocks.apiFetch.mockImplementation(async (path: string) => {
    if (path === '/api/lari/Sessions') {
      return {
        ok: true,
        json: async () => [
          { id: 'session-1', title: 'Old chat' },
          { id: 'session-2', title: 'New chat' },
        ],
      } as Response;
    }
    // loadSession fetches .../history and .../history/events in parallel
    // (Promise.all) per session -- only the exact .../history path for each
    // session is put under this test's manual control; every other path
    // (including both sessions' .../history/events, which do NOT end with
    // '/history') must resolve immediately, or Promise.all would hang
    // forever waiting on a request this test never resolves.
    if (path === '/api/lari/Sessions/session-1/history') {
      return new Promise<Response>((resolve) => { resolveFirst = resolve; });
    }
    if (path === '/api/lari/Sessions/session-2/history') {
      return new Promise<Response>((resolve) => { resolveSecond = resolve; });
    }
    return { ok: true, json: async () => [] } as Response;
  });

  render(<LariChat />);
  fireEvent.click(await screen.findByRole('link', { name: /^Old chat/ }));
  fireEvent.click(screen.getByRole('link', { name: /^New chat/ }));

  resolveSecond?.({ ok: true, json: async () => [{
    id: 'new-message', role: 'assistant', content: 'New session content', createdAt: '2026-01-02T00:00:00Z',
  }] } as Response);
  resolveFirst?.({ ok: true, json: async () => [{
    id: 'old-message', role: 'assistant', content: 'Old session content', createdAt: '2026-01-01T00:00:00Z',
  }] } as Response);

  expect(await screen.findByText('New session content')).toBeInTheDocument();
  expect(screen.queryByText('Old session content')).not.toBeInTheDocument();
});

test('shows persisted history when the optional event timeline cannot be loaded', async () => {
  chatMocks.apiFetch.mockImplementation(async (path: string) => {
    if (path === '/api/lari/Sessions') {
      return {
        ok: true,
        json: async () => [{ id: 'session-1', title: 'Conversation with events unavailable' }],
      } as Response;
    }
    if (path === '/api/lari/Sessions/session-1/history') {
      return {
        ok: true,
        json: async () => [{
          id: 'message-1',
          role: 'assistant',
          content: 'The persisted answer is still visible.',
          createdAt: '2026-01-02T00:00:00Z',
        }],
      } as Response;
    }
    if (path === '/api/lari/Sessions/session-1/history/events') {
      throw new Error('Event store is temporarily unavailable');
    }
    return { ok: true, json: async () => [] } as Response;
  });

  render(<LariChat />);
  fireEvent.click(await screen.findByRole('link', { name: /^Conversation with events unavailable/ }));

  expect(await screen.findByText('The persisted answer is still visible.')).toBeInTheDocument();
  expect(screen.queryByText('Could not load this conversation. Please try again.')).not.toBeInTheDocument();
});

test('opens the conversation of a deep link (initialSessionId) once the chat mounts', async () => {
  const requested: string[] = [];
  chatMocks.apiFetch.mockImplementation(async (path: string) => {
    requested.push(path);
    if (path === '/api/lari/Sessions') {
      return { ok: true, json: async () => [{ id: 'session-7', title: 'Linked chat' }] } as Response;
    }
    if (path === '/api/lari/Sessions/session-7/history') {
      return {
        ok: true,
        json: async () => [{ id: 'm-7', role: 'assistant', content: 'The linked answer.', createdAt: '2026-01-02T00:00:00Z' }],
      } as Response;
    }
    return { ok: true, json: async () => [] } as Response;
  });

  render(<LariChat initialSessionId="session-7" />);

  expect(await screen.findByText('The linked answer.')).toBeInTheDocument();
  expect(requested.filter((path) => path === '/api/lari/Sessions/session-7/history')).toHaveLength(1);
});

test.each([['length', true], ['stop', false]])('an answer that ended with %s shows the incomplete notice: %s', async (finishReason, shown) => {
  chatMocks.startRun.mockImplementationOnce(async (_request, onEvent) => {
    const event = { timestamp: '2026-07-27T14:05:00Z', runId: 'run-1', tenantId: 'default' };
    onEvent({ ...event, type: AgentRunEventType.OutputDeltaProduced, message: 'Half an ans', data: 'Half an ans', sequence: 1 });
    onEvent({ ...event, type: AgentRunEventType.RunCompleted, message: 'Run completed', finishReason, sequence: 2 });
    return { runId: 'run-1' };
  });

  render(<LariChat />);
  fireEvent.change(screen.getByRole('textbox', { name: 'Message' }), { target: { value: 'Write a long text' } });
  fireEvent.click(screen.getByRole('button', { name: 'Send message' }));

  expect(await screen.findByText('Half an ans')).toBeInTheDocument();
  await waitFor(() => expect(screen.queryByText(/This answer is incomplete/) !== null).toBe(shown));
});

test('an answer built on a cut off delegation says it may be incomplete', async () => {
  chatMocks.startRun.mockImplementationOnce(async (_request, onEvent) => {
    const event = { timestamp: '2026-07-27T14:05:00Z', runId: 'run-1', tenantId: 'default' };
    onEvent({
      ...event, type: AgentRunEventType.DelegationCompleted, message: 'Delegation completed', sequence: 1,
      data: { toolCallId: 'call-1', toolName: 'delegate_to_x', childRunId: 'run-2', status: 'Completed', cutOff: true },
    });
    onEvent({ ...event, type: AgentRunEventType.OutputDeltaProduced, message: 'Summary', data: 'Summary', sequence: 2 });
    onEvent({ ...event, type: AgentRunEventType.RunCompleted, message: 'Run completed', finishReason: 'stop', sequence: 3 });
    return { runId: 'run-1' };
  });

  render(<LariChat />);
  fireEvent.change(screen.getByRole('textbox', { name: 'Message' }), { target: { value: 'Ask the specialist' } });
  fireEvent.click(screen.getByRole('button', { name: 'Send message' }));

  expect(await screen.findByText(/an agent it delegated to reached its length limit/)).toBeInTheDocument();
});

test('restores a failed draft and exposes a retry action', async () => {
  chatMocks.lariError = 'run failed';
  chatMocks.startRun.mockRejectedValueOnce(new Error('run failed'));

  render(<LariChat />);
  const messageBox = screen.getByRole('textbox', { name: 'Message' });
  fireEvent.change(messageBox, { target: { value: 'Retry this request' } });
  fireEvent.click(screen.getByRole('button', { name: 'Send message' }));

  await waitFor(() => expect(messageBox).toHaveValue('Retry this request'));
  expect(screen.getByRole('button', { name: 'Retry' })).toBeInTheDocument();
});

// A run that fails before the model starts ends in a clear failed state with the
// reason and a way to retry, not in "Run started" / "Working".
test('shows the failure reason of a failed run and retries the same message', async () => {
  chatMocks.startRun.mockImplementationOnce(async (_request, onEvent) => {
    onEvent({
      type: AgentRunEventType.RunStarted,
      message: 'Run started',
      timestamp: '2026-07-27T14:05:00Z',
      sequence: 1,
      runId: 'run-1',
      tenantId: 'default',
    });
    onEvent({
      type: AgentRunEventType.RunFailed,
      message: 'The OpenRouter module is not enabled for this tenant.',
      timestamp: '2026-07-27T14:05:01Z',
      sequence: 2,
      runId: 'run-1',
      tenantId: 'default',
    });
    return { runId: 'run-1', sessionId: 'session-1' };
  });

  render(<LariChat />);
  fireEvent.change(screen.getByRole('textbox', { name: 'Message' }), {
    target: { value: 'Please try this' },
  });
  fireEvent.click(screen.getByRole('button', { name: 'Send message' }));

  const failure = await screen.findByRole('alert');
  expect(failure).toHaveTextContent('The OpenRouter module is not enabled for this tenant.');
  expect(screen.queryByText('Run started')).not.toBeInTheDocument();
  expect(screen.queryByText('Working')).not.toBeInTheDocument();

  fireEvent.click(within(failure).getByRole('button', { name: 'Retry' }));

  await waitFor(() => expect(chatMocks.startRun).toHaveBeenCalledTimes(2));
  expect(chatMocks.startRun.mock.calls[1][0]).toEqual(
    expect.objectContaining({ input: 'Please try this' })
  );
  // The retry replaces the failed turn instead of stacking a second copy of the question.
  await waitFor(() => expect(screen.getAllByText('Please try this')).toHaveLength(1));
  expect(screen.queryByText('The OpenRouter module is not enabled for this tenant.')).not.toBeInTheDocument();
});

test('reports partial attachment failures without discarding successful files', async () => {
  chatMocks.apiFetch.mockImplementation(async (path: string) => {
    if (path === '/api/FileUpload/parse') {
      const callNumber = chatMocks.apiFetch.mock.calls.filter(([candidate]) => candidate === path).length;
      if (callNumber === 1) {
        return { ok: true, status: 200, json: async () => ({ fileName: 'ok.txt', content: 'ready' }) } as Response;
      }
      return { ok: false, status: 422, json: async () => ({ message: 'Unsupported file' }) } as Response;
    }
    return { ok: true, json: async () => [] } as Response;
  });

  render(<LariChat />);
  const fileInput = document.querySelector('input[type="file"]');
  expect(fileInput).not.toBeNull();
  fireEvent.change(fileInput as HTMLInputElement, {
    target: {
      files: [
        new File(['ready'], 'ok.txt', { type: 'text/plain' }),
        new File(['bad'], 'bad.bin', { type: 'application/octet-stream' }),
      ],
    },
  });

  expect(await screen.findByText('ok.txt')).toBeInTheDocument();
  expect(await screen.findByText(/Could not attach bad\.bin/)).toBeInTheDocument();
});

test('shows a view-trace entry on a settled assistant run and opens the trace', async () => {
  chatMocks.apiFetch.mockImplementation(async (path: string) => {
    if (path === '/api/lari/Sessions') {
      return {
        ok: true,
        json: async () => [{ id: 'session-1', title: 'Old chat' }],
      } as Response;
    }
    if (path.endsWith('/history')) {
      return {
        ok: true,
        json: async () => [{
          id: 'm1',
          role: 'assistant',
          content: 'Settled answer',
          runId: 'run-1',
          createdAt: '2026-01-01T00:00:00Z',
        }],
      } as Response;
    }
    return { ok: true, json: async () => [] } as Response;
  });

  const onOpenRun = vi.fn();
  render(<LariChat onOpenRun={onOpenRun} />);
  fireEvent.click(await screen.findByRole('link', { name: /^Old chat/ }));
  await screen.findByText('Settled answer');

  fireEvent.click(screen.getByRole('button', { name: 'More actions' }));
  fireEvent.click(await screen.findByRole('menuitem', { name: /View trace/ }));
  expect(onOpenRun).toHaveBeenCalledWith('run-1');
});

test('hides the view-trace entry while that run is still in progress', async () => {
  chatMocks.apiFetch.mockImplementation(async (path: string) => {
    if (path === '/api/lari/Sessions') {
      return {
        ok: true,
        json: async () => [{ id: 'session-1', title: 'Old chat' }],
      } as Response;
    }
    if (path.endsWith('/history')) {
      return {
        ok: true,
        json: async () => [{
          id: 'm1',
          role: 'assistant',
          content: 'In-flight answer',
          runId: 'run-1',
          createdAt: '2026-01-01T00:00:00Z',
        }],
      } as Response;
    }
    return { ok: true, json: async () => [] } as Response;
  });

  const view = render(<LariChat onOpenRun={vi.fn()} />);
  fireEvent.click(await screen.findByRole('link', { name: /^Old chat/ }));
  await screen.findByText('In-flight answer');

  // Loading a saved session is intentionally blocked while a run is active;
  // switch the mocked runtime to that state after the history is present so
  // this assertion still targets the trace-link rule itself.
  chatMocks.isRunning = true;
  view.rerender(<LariChat onOpenRun={vi.fn()} />);

  expect(screen.queryByRole('button', { name: 'More actions' })).not.toBeInTheDocument();
});

test('deletes a conversation only after the confirmation is accepted', async () => {
  chatMocks.apiFetch.mockImplementation(async (path: string, init?: RequestInit) => {
    const method = init?.method || 'GET';
    if (path === '/api/lari/Sessions' && method === 'GET') {
      return {
        ok: true,
        json: async () => [{
          id: 'session-1',
          title: 'Old chat',
          createdAt: '2026-01-01T00:00:00Z',
          agentName: 'DefaultAgent',
        }],
      } as Response;
    }
    if (path === '/api/lari/Sessions/session-1' && method === 'DELETE') {
      return { ok: true, json: async () => ({}) } as Response;
    }
    return { ok: true, json: async () => [] } as Response;
  });

  // Wrapped in LariThemeProvider (unlike the other renders in this file):
  // the delete flow uses useLariConfirm, which resolves via antd's App
  // context (see design-system/hooks/useLariConfirm.ts) - without it, the
  // confirm dialog falls back to antd's static Modal.confirm, which renders
  // into a separate React root and has flaky event delegation on rapid
  // re-invocation under React 18/19 (verified in isolation while debugging
  // this test). Matches how the app is actually wrapped in index.tsx.
  render(<LariThemeProvider><LariChat /></LariThemeProvider>);

  const openDelete = async () => {
    fireEvent.click(await screen.findByRole('button', { name: 'More actions for Old chat' }));
    fireEvent.click(await screen.findByRole('menuitem', { name: /Delete/ }));
  };
  await openDelete();

  // antd's Modal.confirm doesn't unmount a dismissed dialog immediately (it
  // just becomes display:none), so scope by role (which excludes
  // display:none) rather than by text, which could match a stale dialog
  // once this test opens a second one below.
  let confirmDialog = await screen.findByRole('dialog');
  expect(
    within(confirmDialog).getByText('Delete the conversation "Old chat"? This cannot be undone.')
  ).toBeInTheDocument();
  fireEvent.click(within(confirmDialog).getByRole('button', { name: 'Cancel' }));
  expect(screen.getByText('Old chat')).toBeInTheDocument();
  await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument());

  await openDelete();
  confirmDialog = await screen.findByRole('dialog');
  fireEvent.click(within(confirmDialog).getByRole('button', { name: 'Delete' }));

  await waitFor(() => expect(screen.queryByText('Old chat')).not.toBeInTheDocument());
});

test('lists conversations as real links under a day heading, with the agent and time under the title', async () => {
  chatMocks.apiFetch.mockImplementation(async (path: string) => {
    if (path === '/api/lari/Sessions') {
      return { ok: true, json: async () => [{ id: 's-1', title: 'Refund policy', createdAt: '2026-01-01T09:00:00Z', agentName: 'Support Bot' }] } as Response;
    }
    return { ok: true, json: async () => [] } as Response;
  });
  render(<LariThemeProvider><LariChat /></LariThemeProvider>);

  const link = await screen.findByRole('link', { name: /Refund policy/ });
  expect(link).toHaveAttribute('href', '/chat/s-1');
  expect(link).toHaveTextContent('Support Bot');
  expect(screen.getByRole('region', { name: 'January 2026' })).toBeInTheDocument();
});

test('shows no counter for an ordinary message and no 32,000-character limit anywhere', async () => {
  render(<LariChat />);
  const box = await screen.findByRole('textbox', { name: 'Message' });
  fireEvent.change(box, { target: { value: 'Hello' } });

  expect(document.getElementById('composer-counter')).toBeNull();
  expect(box).not.toHaveAttribute('maxlength');
  expect(screen.queryByText(/32[.,]000/)).not.toBeInTheDocument();
  expect(box).toHaveAttribute('aria-describedby', 'composer-help');
});

test('shows the counter from 8,000 characters, formatted with the tenant locale', async () => {
  const { unmount } = render(<LariChat />);
  fireEvent.change(await screen.findByRole('textbox', { name: 'Message' }), { target: { value: 'a'.repeat(7_999) } });
  expect(document.getElementById('composer-counter')).toBeNull();
  fireEvent.change(screen.getByRole('textbox', { name: 'Message' }), { target: { value: 'a'.repeat(8_000) } });
  expect(document.getElementById('composer-counter')).toHaveTextContent('8,000 characters · about 2,000 tokens');
  unmount();

  render(<LariLocaleProvider locale="pt-BR"><LariChat /></LariLocaleProvider>);
  fireEvent.change(await screen.findByRole('textbox', { name: 'Message' }), { target: { value: 'a'.repeat(9_000) } });
  expect(document.getElementById('composer-counter')).toHaveTextContent('9.000 characters');
});

test('announces that long text is attached as a file once it is past the inline limit', async () => {
  render(<LariChat />);
  const box = await screen.findByRole('textbox', { name: 'Message' });

  // The live region is mounted from the start, so a notice that appears with a large paste is announced too.
  const notice = document.getElementById('composer-notice');
  expect(notice).not.toBeNull();
  expect(notice).toHaveAttribute('role', 'status');
  expect(notice).toHaveAttribute('aria-live', 'polite');
  expect(notice).toBeEmptyDOMElement();

  fireEvent.change(box, { target: { value: 'a'.repeat(10_000) } });
  expect(document.getElementById('composer-notice')).toBe(notice);
  expect(notice).toBeEmptyDOMElement();

  fireEvent.change(box, { target: { value: 'a'.repeat(12_001) } });
  expect(document.getElementById('composer-notice')).toBe(notice);
  expect(notice).toHaveTextContent('Long text is attached as a file for the agent');
  expect(box.getAttribute('aria-describedby')).toBe('composer-help composer-counter composer-notice');

  fireEvent.change(box, { target: { value: 'short again' } });
  expect(document.getElementById('composer-counter')).toBeNull();
  expect(notice).toBeEmptyDOMElement();
});

test('a paste that jumps straight from an empty box to 50,000 characters fills the same live region', async () => {
  render(<LariChat />);
  const box = await screen.findByRole('textbox', { name: 'Message' });
  const notice = document.getElementById('composer-notice');

  fireEvent.change(box, { target: { value: 'b'.repeat(50_000) } });

  expect(document.getElementById('composer-notice')).toBe(notice);
  expect(notice).toHaveTextContent('attached as a file');
  expect(document.getElementById('composer-counter')).toHaveTextContent('50,000 characters');
});

function limitsFetch(limits: unknown, status = 200) {
  chatMocks.apiFetch.mockImplementation(async (path: string) => {
    if (path === '/api/lari/chat/limits') {
      return { ok: status === 200, status, json: async () => limits } as Response;
    }
    return {
      ok: true,
      json: async () => path === '/api/lari/agents'
        ? [{ id: 'default-agent-id', name: 'Default Agent', description: '', isDefault: true }]
        : [],
    } as Response;
  });
}

test("follows the host's limits from before the first send: the counter, the file note and the absolute limit", async () => {
  limitsFetch({ inlineInputCharacters: 5_000, maxInputCharacters: 20_000, previewCharacters: 800 });
  render(<LariChat />);
  const box = await screen.findByRole('textbox', { name: 'Message' });
  await waitFor(() => expect(chatMocks.apiFetch).toHaveBeenCalledWith('/api/lari/chat/limits'));

  // Two thirds of the host's inline limit: the counter appears before the default 8,000.
  fireEvent.change(box, { target: { value: 'a'.repeat(3_000) } });
  expect(document.getElementById('composer-counter')).toBeNull();
  fireEvent.change(box, { target: { value: 'a'.repeat(4_000) } });
  await waitFor(() => expect(document.getElementById('composer-counter')).toHaveTextContent('over 5,000 it is attached as a file'));
  expect(document.getElementById('composer-notice')).toBeEmptyDOMElement();

  fireEvent.change(box, { target: { value: 'a'.repeat(6_000) } });
  expect(document.getElementById('composer-notice')).toHaveTextContent('Long text is attached as a file for the agent');
  expect(screen.getByRole('button', { name: 'Send message' })).not.toBeDisabled();

  fireEvent.change(box, { target: { value: 'a'.repeat(20_001) } });
  expect(document.getElementById('composer-notice')).toHaveTextContent('over the limit of 20,000 characters');
  expect(screen.getByRole('button', { name: 'Send message' })).toBeDisabled();
  fireEvent.keyDown(box, { key: 'Enter' });
  expect(chatMocks.startRun).not.toHaveBeenCalled();
});

test('keeps the defaults when the host does not answer the limits or answers something else', async () => {
  limitsFetch({ message: 'nope' }, 404);
  const { unmount } = render(<LariChat />);
  const box = await screen.findByRole('textbox', { name: 'Message' });
  await waitFor(() => expect(chatMocks.apiFetch).toHaveBeenCalledWith('/api/lari/chat/limits'));
  fireEvent.change(box, { target: { value: 'a'.repeat(8_000) } });
  expect(document.getElementById('composer-counter')).toHaveTextContent('over 12,000 it is attached as a file');
  fireEvent.change(box, { target: { value: 'a'.repeat(300_000) } });
  expect(screen.getByRole('button', { name: 'Send message' })).not.toBeDisabled();
  unmount();

  limitsFetch([]);
  render(<LariChat />);
  fireEvent.change(await screen.findByRole('textbox', { name: 'Message' }), { target: { value: 'a'.repeat(8_000) } });
  expect(document.getElementById('composer-counter')).toHaveTextContent('over 12,000');
});

test('sends a message of 200,000 characters without a cap and shows it collapsed with a file badge', async () => {
  render(<LariChat />);
  const text = `${'The quick brown fox jumps over the lazy dog.\n'.repeat(4_500)}`;
  expect(text.length).toBeGreaterThan(200_000 - 1_000);
  fireEvent.change(await screen.findByRole('textbox', { name: 'Message' }), { target: { value: text } });
  fireEvent.click(screen.getByRole('button', { name: 'Send message' }));

  await waitFor(() => expect(chatMocks.startRun).toHaveBeenCalledTimes(1));
  expect(chatMocks.startRun.mock.calls[0][0].input).toHaveLength(text.trim().length);

  const message = (await screen.findByLabelText('Your message'));
  expect(within(message).getByRole('note')).toHaveTextContent(/Saved as file/);
  expect(within(message).getByRole('note')).toHaveTextContent(/lines/);
  const toggle = within(message).getByRole('button', { name: 'Show more' });
  expect(toggle).toHaveAttribute('aria-expanded', 'false');
  // The collapsed view holds a preview, not the 200,000 characters.
  expect((message.textContent ?? '').length).toBeLessThan(3_000);

  fireEvent.click(toggle);
  expect(within(message).getByRole('button', { name: 'Show less' })).toHaveAttribute('aria-expanded', 'true');
  expect((message.textContent ?? '').length).toBeGreaterThan(190_000);
});

test('reads the full text of a saved message from the session when Show more is pressed after a reload', async () => {
  chatMocks.apiFetch.mockImplementation(async (path: string) => {
    if (path === '/api/lari/Sessions') {
      return { ok: true, json: async () => [{ id: 'session-1', title: 'Big chat' }] } as Response;
    }
    if (path === '/api/lari/Sessions/session-1/history/events') return { ok: true, json: async () => [] } as Response;
    if (path === '/api/lari/Sessions/session-1/history') {
      return {
        ok: true,
        json: async () => [{
          id: 'm1',
          role: 'user',
          content: 'PREVIEW-START of the message',
          createdAt: '2026-01-01T00:00:00Z',
          largeInput: {
            fileId: 'abc123',
            fileName: 'message-20260101-000000-abc123.txt',
            characters: 200_000,
            lines: 4_000,
            approxTokens: 50_000,
            delivery: 'File',
          },
        }],
      } as Response;
    }
    if (path === '/api/lari/Sessions/session-1/large-inputs/abc123') {
      return { ok: true, json: async () => ({ text: `PREVIEW-START of the message\n${'x'.repeat(5_000)}\nTHE-END` }) } as Response;
    }
    return { ok: true, json: async () => [] } as Response;
  });

  render(<LariChat />);
  fireEvent.click(await screen.findByText('Big chat'));

  const message = await screen.findByLabelText('Your message');
  const badge = within(message).getByRole('note');
  expect(badge).toHaveTextContent('Saved as file');
  expect(badge).toHaveTextContent('message-20260101-000000-abc123.txt');
  expect(badge).toHaveTextContent('200,000 characters');
  expect(badge).toHaveTextContent('4,000 lines');
  expect(message).toHaveTextContent('PREVIEW-START of the message');
  expect(message).not.toHaveTextContent('THE-END');

  fireEvent.click(within(message).getByRole('button', { name: 'Show more' }));
  await waitFor(() => expect(message).toHaveTextContent('THE-END'));
  expect(chatMocks.apiFetch).toHaveBeenCalledWith('/api/lari/Sessions/session-1/large-inputs/abc123');
});

test('Enter sends, Shift+Enter keeps the line break and an IME composition never sends', async () => {
  render(<LariChat />);
  const box = await screen.findByRole('textbox', { name: 'Message' });
  fireEvent.change(box, { target: { value: 'line one' } });

  fireEvent.keyDown(box, { key: 'Enter', shiftKey: true });
  expect(chatMocks.startRun).not.toHaveBeenCalled();

  // The Enter that confirms a composition (Japanese, Chinese, Korean) is not a send, however the browser reports it.
  fireEvent.compositionStart(box);
  fireEvent.keyDown(box, { key: 'Enter' });
  fireEvent.compositionEnd(box);
  fireEvent.keyDown(box, { key: 'Enter', keyCode: 229 });
  expect(chatMocks.startRun).not.toHaveBeenCalled();

  fireEvent.keyDown(box, { key: 'Enter' });
  await waitFor(() => expect(chatMocks.startRun).toHaveBeenCalledTimes(1));
});

test('a file dropped on the composer is attached like a chosen one', async () => {
  chatMocks.apiFetch.mockImplementation(async (path: string) => {
    if (path === '/api/FileUpload/parse') {
      return { ok: true, status: 200, json: async () => ({ fileName: 'dropped.txt', fileId: 'f1', content: 'x' }) } as Response;
    }
    return { ok: true, json: async () => [] } as Response;
  });
  render(<LariChat />);
  const box = await screen.findByRole('textbox', { name: 'Message' });

  fireEvent.drop(box, { dataTransfer: { files: [new File(['x'], 'dropped.txt', { type: 'text/plain' })], types: ['Files'] } });

  expect(await screen.findByText('dropped.txt')).toBeInTheDocument();
  expect(chatMocks.apiFetch).toHaveBeenCalledWith('/api/FileUpload/parse', expect.objectContaining({ method: 'POST' }));
});

test('the composer has an attach button and uploads an invoice chosen with it', async () => {
  chatMocks.apiFetch.mockImplementation(async (path: string) => {
    if (path === '/api/FileUpload/parse') {
      return { ok: true, status: 200, json: async () => ({ fileName: 'invoice.pdf', fileId: 'f1', content: 'x' }) } as Response;
    }
    return { ok: true, json: async () => [] } as Response;
  });
  render(<LariChat />);
  expect(await screen.findByRole('button', { name: 'Attach files' })).toBeEnabled();
  const picker = document.querySelector<HTMLInputElement>('input[type="file"]')!;
  expect(picker.accept).toContain('application/pdf');

  fireEvent.change(picker, { target: { files: [new File(['%PDF-1.7'], 'invoice.pdf', { type: 'application/pdf' })] } });

  expect(await screen.findByText('invoice.pdf')).toBeInTheDocument();
  expect(chatMocks.apiFetch).toHaveBeenCalledWith('/api/FileUpload/parse', expect.objectContaining({ method: 'POST' }));
});

test('shows message times in the tenant time zone', async () => {
  render(<LariLocaleProvider locale="en-US" timeZone="Asia/Tokyo"><LariChat /></LariLocaleProvider>);
  fireEvent.change(await screen.findByRole('textbox', { name: 'Message' }), { target: { value: 'Hi' } });
  fireEvent.click(screen.getByRole('button', { name: 'Send message' }));

  const response = await screen.findByText('Hello! How can I assist you today?');
  const assistantMessage = response.closest('article');
  // The streamed event is stamped 14:05Z; Tokyo is UTC+9.
  await waitFor(() => {
    expect(assistantMessage?.querySelector('.message__meta span')?.textContent).toBe('23:05');
  });
});

test('badges a message sent in this tab from what the host reported, and follows the host inline limit', async () => {
  chatMocks.startRun.mockImplementationOnce(async () => ({
    runId: 'run-big',
    sessionId: 'session-big',
    inlineInputCharacters: 5_000,
    largeInput: {
      delivery: 'PreviewOnly',
      fileId: 'f-live',
      fileName: 'message-live.txt',
      characters: 13_000,
      lines: 1,
      approxTokens: 3_250,
      previewCharacters: 1_500,
    },
  }));
  render(<LariChat />);
  const box = await screen.findByRole('textbox', { name: 'Message' });
  // 13,000 characters: the default limit (12,000) would badge it as a file the agent can read.
  fireEvent.change(box, { target: { value: 'z'.repeat(13_000) } });
  fireEvent.click(screen.getByRole('button', { name: 'Send message' }));

  const message = await screen.findByLabelText('Your message');
  await waitFor(() => expect(within(message).getByRole('note')).toHaveTextContent('agent saw only the start'));
  expect(within(message).getByRole('note')).toHaveTextContent('message-live.txt');

  // The host's own limit (5,000) now drives the composer note.
  fireEvent.change(await screen.findByRole('textbox', { name: 'Message' }), { target: { value: 'q'.repeat(6_000) } });
  expect(document.getElementById('composer-notice')).toHaveTextContent('attached as a file');
});

test('Show more on a saved message whose file expired says so instead of showing an error', async () => {
  chatMocks.apiFetch.mockImplementation(async (path: string) => {
    if (path === '/api/lari/Sessions') {
      return { ok: true, json: async () => [{ id: 'session-1', title: 'Old chat' }] } as Response;
    }
    if (path === '/api/lari/Sessions/session-1/history/events') return { ok: true, json: async () => [] } as Response;
    if (path === '/api/lari/Sessions/session-1/history') {
      return {
        ok: true,
        json: async () => [{
          id: 'm1',
          role: 'user',
          content: 'PREVIEW-START',
          createdAt: '2026-01-01T00:00:00Z',
          largeInput: { fileId: 'abc123', fileName: 'message-old.txt', characters: 50_000, lines: 900, approxTokens: 12_500, delivery: 'File' },
        }],
      } as Response;
    }
    if (path === '/api/lari/Sessions/session-1/large-inputs/abc123') {
      return { ok: false, status: 404, json: async () => ({ code: 'large_input_not_found' }) } as Response;
    }
    return { ok: true, json: async () => [] } as Response;
  });

  render(<LariChat />);
  fireEvent.click(await screen.findByText('Old chat'));
  const message = await screen.findByLabelText('Your message');

  fireEvent.click(within(message).getByRole('button', { name: 'Show more' }));

  await waitFor(() => expect(message).toHaveTextContent('no longer available'));
  expect(within(message).queryByRole('alert')).toBeNull();
  expect(within(message).queryByRole('button', { name: 'Retry' })).toBeNull();
});

test('Show more reports a file that was modified after it was sent', async () => {
  chatMocks.apiFetch.mockImplementation(async (path: string) => {
    if (path === '/api/lari/Sessions') {
      return { ok: true, json: async () => [{ id: 'session-1', title: 'Edited chat' }] } as Response;
    }
    if (path === '/api/lari/Sessions/session-1/history/events') return { ok: true, json: async () => [] } as Response;
    if (path === '/api/lari/Sessions/session-1/history') {
      return {
        ok: true,
        json: async () => [{
          id: 'm1',
          role: 'user',
          content: 'PREVIEW-START',
          createdAt: '2026-01-01T00:00:00Z',
          largeInput: { fileId: 'abc123', fileName: 'message-edited.txt', characters: 50_000, lines: 900, approxTokens: 12_500, delivery: 'File' },
        }],
      } as Response;
    }
    if (path === '/api/lari/Sessions/session-1/large-inputs/abc123') {
      return { ok: true, json: async () => ({ text: 'PREVIEW-START and what is there now', modifiedSinceSent: true }) } as Response;
    }
    return { ok: true, json: async () => [] } as Response;
  });

  render(<LariChat />);
  fireEvent.click(await screen.findByText('Edited chat'));
  const message = await screen.findByLabelText('Your message');

  fireEvent.click(within(message).getByRole('button', { name: 'Show more' }));

  await waitFor(() => expect(message).toHaveTextContent('what is there now'));
  expect(message).toHaveTextContent('This file was modified after it was sent.');
});

test('expanding a 5,000,000-character message of this tab keeps the page bounded', async () => {
  render(<LariChat />);
  const text = 'The quick brown fox jumps over the lazy dog.\n'.repeat(111_112);
  expect(text.length).toBeGreaterThan(5_000_000);
  fireEvent.change(await screen.findByRole('textbox', { name: 'Message' }), { target: { value: text } });
  fireEvent.click(screen.getByRole('button', { name: 'Send message' }));

  const message = await screen.findByLabelText('Your message');
  fireEvent.click(within(message).getByRole('button', { name: 'Show more' }));

  expect(message).toHaveTextContent('Showing the first 200,000 of');
  expect((message.textContent ?? '').length).toBeLessThan(205_000);
  expect(within(message).getByRole('button', { name: 'Download full text' })).toBeInTheDocument();
});

const waitingEvent = (sequence: number, type: AgentRunEventType, data?: unknown) => ({
  type,
  message: '',
  data,
  timestamp: '2026-07-27T14:05:00Z',
  sequence,
  runId: 'run-1',
  tenantId: 'default',
});

const activityGroupTag = () => document.querySelector('.action-group .ant-collapse-header .lari-status-tag');

test.each([
  [
    'an answer',
    'Waiting for your answer',
    [
      waitingEvent(2, AgentRunEventType.UserQuestionAsked, {
        toolCallId: 'ask-1',
        questions: [{ header: 'Format', question: 'Which format?', options: [{ label: '16:9' }, { label: '9:16' }] }],
      }),
    ],
  ],
  [
    'an approval',
    'Needs approval',
    [waitingEvent(2, AgentRunEventType.ApprovalRequested, { toolCallId: 'write-1', toolName: 'write_file', arguments: {} })],
  ],
])('the agent activity of a run that waits for %s never reads complete', async (_what, label, events) => {
  chatMocks.startRun.mockImplementation(async (_request, onEvent) => {
    chatMocks.isRunning = true;
    onEvent(waitingEvent(1, AgentRunEventType.RunStarted));
    events.forEach(onEvent);
    return { runId: 'run-1', sessionId: '019fa153-33ce-7f3e-8990-ee92c4f17c1f' };
  });
  render(<LariChat />);

  fireEvent.change(screen.getByRole('textbox', { name: 'Message' }), { target: { value: 'Go' } });
  fireEvent.click(screen.getByRole('button', { name: 'Send message' }));

  await waitFor(() => expect(activityGroupTag()).toHaveTextContent(label));
});

// A stream that broke after some text was shown: the host saved the text and the run says it can continue.
test('offers Continue on an interrupted answer and sends a continuation turn', async () => {
  chatMocks.startRun.mockImplementationOnce(async (_request, onEvent) => {
    onEvent({
      type: AgentRunEventType.RunStarted,
      message: 'Run started',
      timestamp: '2026-07-27T14:05:00Z',
      sequence: 1,
      runId: 'run-1',
      tenantId: 'default',
    });
    onEvent({
      type: AgentRunEventType.RunFailed,
      message: 'The model connection dropped.',
      timestamp: '2026-07-27T14:05:01Z',
      sequence: 2,
      runId: 'run-1',
      tenantId: 'default',
      data: { reason: 'stream_interrupted', partialOutput: true, canContinue: true },
    });
    return { runId: 'run-1', sessionId: 'session-1' };
  });

  render(<LariChat />);
  fireEvent.change(screen.getByRole('textbox', { name: 'Message' }), { target: { value: 'Write a long story' } });
  fireEvent.click(screen.getByRole('button', { name: 'Send message' }));

  const failure = await screen.findByRole('alert');
  expect(within(failure).queryByRole('button', { name: 'Retry' })).not.toBeInTheDocument();
  fireEvent.click(within(failure).getByRole('button', { name: 'Continue' }));

  await waitFor(() => expect(chatMocks.startRun).toHaveBeenCalledTimes(2));
  expect(chatMocks.startRun.mock.calls[1][0]).toEqual(
    expect.objectContaining({ input: 'Continue your previous answer from where it stopped.' })
  );
  // The question stays: the failed turn is continued, not replaced.
  expect(screen.getAllByText('Write a long story')).toHaveLength(1);
});
