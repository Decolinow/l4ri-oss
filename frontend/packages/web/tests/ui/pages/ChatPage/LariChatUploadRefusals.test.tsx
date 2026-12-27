import React from 'react';
import { fireEvent, render, screen } from '@testing-library/react';
import { beforeEach, expect, test, vi } from 'vitest';
import LariChat from '../../../../dist/pages/ChatPage/LariChat.js';

// A refused file says why, offers to try again only when that can work, and the message is where the person is looking.
vi.setConfig({ testTimeout: 20000 });

const chatMocks = vi.hoisted(() => ({ apiFetch: vi.fn(), parse: null as null | (() => Response) }));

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
      roles: [], permissions: [], authenticationProviders: ['password'], isActive: true,
      createdAt: '2026-07-27T10:00:00Z', updatedAt: '2026-07-27T10:00:00Z',
    },
    accessToken: 'test-token',
    logout: vi.fn(),
    apiFetch: chatMocks.apiFetch,
  }),
}));

const json = (body: unknown, status = 200) => new Response(JSON.stringify(body), { status, headers: { 'content-type': 'application/json' } });

beforeEach(() => {
  chatMocks.parse = null;
  chatMocks.apiFetch.mockReset().mockImplementation(async (path: string) => (
    path === '/api/FileUpload/parse' ? chatMocks.parse!() : json([])));
});

const pick = (name: string) => fireEvent.change(
  screen.getByLabelText('Attach files', { selector: 'input' }),
  { target: { files: [new File(['data'], name, { type: 'application/octet-stream' })] } },
);

test('a refused file says why and does not offer a retry that cannot work', async () => {
  chatMocks.parse = () => json({ message: 'Audio files cannot be attached.' }, 400);
  render(<LariChat />);

  pick('note.wav');

  const alert = await screen.findByText(/Could not attach note\.wav: Audio files cannot be attached\./);
  expect(alert.textContent).not.toMatch(/retry|again/i);
  // Next to the composer: on an empty conversation the message list ends behind it.
  expect(alert.closest('.composer-wrap')).not.toBeNull();
});

test('a failure of the host can be tried again', async () => {
  chatMocks.parse = () => json({ message: 'Internal server error while parsing the file.' }, 500);
  render(<LariChat />);

  pick('report.pdf');

  expect(await screen.findByText(/Could not attach report\.pdf\. Select it again to retry\./)).toBeInTheDocument();
});
