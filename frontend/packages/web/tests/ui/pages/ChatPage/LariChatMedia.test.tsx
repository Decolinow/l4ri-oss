import React from 'react';
import { render, screen, within } from '@testing-library/react';
import { beforeEach, expect, test, vi } from 'vitest';
import LariChat from '../../../../dist/pages/ChatPage/LariChat.js';
import { LariThemeProvider } from '../../../../dist/design-system/theme/index.js';
import { MediaViewerProvider } from '../../../../dist/features/chat/media/mediaLabels.js';

// A history message that carries media parts shows them in the message list, and a conversation without media is unchanged.
vi.setConfig({ testTimeout: 20000 });

const chatMocks = vi.hoisted(() => ({ apiFetch: vi.fn() }));

vi.mock('../../../../dist/hooks/useLari.js', () => ({
  useLari: () => ({
    isRunning: false,
    error: null,
    connectionStatus: 'connected',
    startRun: vi.fn(),
    approveTool: vi.fn(),
    resetRunState: vi.fn(),
    reconnect: vi.fn(),
  }),
}));

vi.mock('../../../../dist/app/AuthContext.js', () => ({
  useAuth: () => ({
    profile: {
      userId: 'user-1', tenantId: 'default', userName: 'ada', email: 'user@example.com', displayName: 'Ada Lovelace',
      roles: ['Administrator'], permissions: [], authenticationProviders: ['password'], isActive: true,
      createdAt: '2026-07-27T10:00:00Z', updatedAt: '2026-07-27T10:00:00Z',
    },
    accessToken: 'test-token',
    logout: vi.fn(),
    apiFetch: chatMocks.apiFetch,
  }),
}));

const json = (value: unknown, status = 200) => ({ ok: status < 300, status, json: async () => value } as Response);
const future = new Date(Date.now() + 5 * 86_400_000).toISOString();
const past = new Date(Date.now() - 86_400_000).toISOString();
const image = { mediaId: 'img-1', kind: 'image', contentType: 'image/png', sizeBytes: 100, fileName: 'sunrise.png', expiresAt: future, state: 'available' };
const old = { mediaId: 'img-2', kind: 'video', contentType: 'video/mp4', sizeBytes: 100, fileName: 'old.mp4', expiresAt: past, state: 'expired' };

let history: Array<Record<string, unknown>> = [];
let accessCalls: string[] = [];

beforeEach(() => {
  accessCalls = [];
  history = [
    { id: 'u1', role: 'user', content: 'Make a picture', createdAt: '2026-01-02T00:00:00Z' },
    { id: 'a1', role: 'assistant', content: 'Here is the picture.', createdAt: '2026-01-02T00:00:01Z', mediaParts: [image, old] },
  ];
  chatMocks.apiFetch.mockReset();
  chatMocks.apiFetch.mockImplementation(async (path: string, init?: RequestInit) => {
    if (path === '/api/lari/Sessions' && !init?.method) return json([{ id: 's1', title: 'Pictures' }]);
    if (path === '/api/lari/agents') return json([{ id: 'default-agent-id', name: 'Default Agent', description: '', isDefault: true }]);
    if (/\/history$/.test(path)) return json(history);
    const access = /^\/api\/lari\/media\/([^/]+)\/access$/.exec(path);
    if (access) {
      accessCalls.push(`${access[1]} ${JSON.parse(String(init?.body)).disposition}`);
      return json({ url: `https://files.example/${access[1]}.png` });
    }
    return json([]);
  });
});

test('shows the media of a history message in the list, with the session client', async () => {
  render(<LariThemeProvider><LariChat initialSessionId="s1" /></LariThemeProvider>);

  expect(await screen.findByText('Here is the picture.')).toBeInTheDocument();
  const img = await screen.findByAltText('Image sunrise.png');
  expect(img).toHaveAttribute('src', 'https://files.example/img-1.png');
  expect(accessCalls).toEqual(['img-1 inline']);
  // The expired part is shown as expired, in the same message, without an access request.
  const article = img.closest('article') as HTMLElement;
  expect(within(article).getByText('This media has expired and is no longer available.')).toBeInTheDocument();
  expect(screen.getByText('Make a picture')).toBeInTheDocument();
});

test('a conversation without media parts renders no viewer', async () => {
  history = [{ id: 'a1', role: 'assistant', content: 'Just text.', createdAt: '2026-01-02T00:00:01Z' }];
  const { container } = render(<LariThemeProvider><LariChat initialSessionId="s1" /></LariThemeProvider>);
  expect(await screen.findByText('Just text.')).toBeInTheDocument();
  expect(container.querySelector('.lari-media')).toBeNull();
  expect(accessCalls).toEqual([]);
});

test('uses the client and the labels of the host provider', async () => {
  const client = { requestAccess: vi.fn(async () => ({ url: 'https://host.example/own.png' })), deleteMedia: vi.fn() };
  render(
    <LariThemeProvider>
      <MediaViewerProvider client={client} labels={{ expired: 'Prazo encerrado.' }}>
        <LariChat initialSessionId="s1" />
      </MediaViewerProvider>
    </LariThemeProvider>,
  );
  expect(await screen.findByAltText('Image sunrise.png')).toHaveAttribute('src', 'https://host.example/own.png');
  expect(screen.getByText('Prazo encerrado.')).toBeInTheDocument();
  expect(accessCalls).toEqual([]);
});
