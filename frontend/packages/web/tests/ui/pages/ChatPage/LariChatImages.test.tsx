import React from 'react';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { beforeEach, expect, test, vi } from 'vitest';
import LariChat from '../../../../dist/pages/ChatPage/LariChat.js';

vi.setConfig({ testTimeout: 20000 });

const chatMocks = vi.hoisted(() => ({
  startRun: vi.fn(),
  apiFetch: vi.fn(),
  imageUpload: { enabled: true, maxBytes: 1_048_576, contentTypes: ['image/png', 'image/jpeg', 'image/webp'] } as unknown,
  uploadResponse: null as null | (() => Response),
}));

vi.mock('../../../../dist/hooks/useLari.js', () => ({
  useLari: () => ({
    isRunning: false,
    error: null,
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
      userId: 'user-1', tenantId: 'default', userName: 'ada', email: 'user@example.com', displayName: 'Ada Lovelace',
      roles: ['Administrator'], permissions: [], authenticationProviders: ['password'], isActive: true,
      createdAt: '2026-07-27T10:00:00Z', updatedAt: '2026-07-27T10:00:00Z',
    },
    accessToken: 'test-token',
    logout: vi.fn(),
    apiFetch: chatMocks.apiFetch,
  }),
}));

const json = (body: unknown, status = 200, headers: Record<string, string> = {}) =>
  new Response(JSON.stringify(body), { status, headers: { 'content-type': 'application/json', ...headers } });

const uploaded = () => json({ mediaId: 'media-1', kind: 'image', contentType: 'image/png', sizeBytes: 2048, width: 640, height: 480, expiresAt: '2026-12-20T00:00:00Z' });

beforeEach(() => {
  chatMocks.imageUpload = { enabled: true, maxBytes: 1_048_576, contentTypes: ['image/png', 'image/jpeg', 'image/webp'] };
  chatMocks.uploadResponse = uploaded;
  chatMocks.apiFetch.mockReset();
  chatMocks.apiFetch.mockImplementation(async (path: string) => {
    if (path === '/api/lari/chat/limits') {
      return json({ inlineInputCharacters: 12000, maxInputCharacters: 100000, previewCharacters: 1500, imageUpload: chatMocks.imageUpload });
    }
    if (path === '/api/lari/media/uploads') return chatMocks.uploadResponse!();
    if (path === '/api/lari/agents') return json([{ id: 'default-agent-id', name: 'Default Agent', description: '', isDefault: true }]);
    return json([]);
  });
  chatMocks.startRun.mockReset();
  chatMocks.startRun.mockResolvedValue({ runId: 'run-1', sessionId: 'session-1' });
  URL.createObjectURL = vi.fn(() => 'blob:preview-1');
  URL.revokeObjectURL = vi.fn();
});

const pick = (file: File) => {
  const input = screen.getByLabelText('Attach files', { selector: 'input' }) as HTMLInputElement;
  fireEvent.change(input, { target: { files: [file] } });
};
const png = (name = 'photo.png', size = 2048) => new File([new Uint8Array(size)], name, { type: 'image/png' });
const uploadCalls = () => chatMocks.apiFetch.mock.calls.filter(([path]) => path === '/api/lari/media/uploads');

test('the picker accepts PNG, JPEG and WebP only when the host turns picture upload on', async () => {
  const { unmount } = render(<LariChat />);
  const input = screen.getByLabelText('Attach files', { selector: 'input' }) as HTMLInputElement;
  await waitFor(() => expect(input.accept).toContain('image/webp'));
  expect(input.accept).toContain('image/png');
  expect(input.accept).toContain('image/jpeg');
  expect(input.accept).toContain('application/pdf');
  unmount();

  chatMocks.imageUpload = { enabled: false, maxBytes: null, contentTypes: null };
  render(<LariChat />);
  const off = screen.getByLabelText('Attach files', { selector: 'input' }) as HTMLInputElement;
  await waitFor(() => expect(chatMocks.apiFetch).toHaveBeenCalledWith('/api/lari/chat/limits'));
  expect(off.accept).not.toContain('image/');
});

test('a chosen picture is uploaded to the media route, shows a thumbnail chip and can be removed', async () => {
  render(<LariChat />);
  await waitFor(() => expect(chatMocks.apiFetch).toHaveBeenCalledWith('/api/lari/chat/limits'));
  await screen.findByLabelText('Attach files', { selector: 'input' });
  await waitFor(() => expect((screen.getByLabelText('Attach files', { selector: 'input' }) as HTMLInputElement).accept).toContain('image/png'));

  pick(png());

  expect(await screen.findByRole('button', { name: 'Remove photo.png' })).toBeInTheDocument();
  expect(uploadCalls()).toHaveLength(1);
  expect(uploadCalls()[0][0]).toBe('/api/lari/media/uploads');
  expect((uploadCalls()[0][1] as RequestInit).body).toBeInstanceOf(FormData);
  expect(chatMocks.apiFetch.mock.calls.some(([path]) => path === '/api/FileUpload/parse')).toBe(false);
  expect(document.querySelector('.image-chip__thumb')).toHaveAttribute('src', 'blob:preview-1');

  fireEvent.click(screen.getByRole('button', { name: 'Remove photo.png' }));
  expect(screen.queryByRole('button', { name: 'Remove photo.png' })).not.toBeInTheDocument();
  expect(URL.revokeObjectURL).toHaveBeenCalledWith('blob:preview-1');
  expect(chatMocks.apiFetch).toHaveBeenCalledWith('/api/lari/media/media-1', { method: 'DELETE' });
});

test('a picture alone can be sent and the run carries its media id, not bytes', async () => {
  render(<LariChat />);
  await waitFor(() => expect((screen.getByLabelText('Attach files', { selector: 'input' }) as HTMLInputElement).accept).toContain('image/png'));
  pick(png());
  await screen.findByRole('button', { name: 'Remove photo.png' });

  const send = screen.getByRole('button', { name: /send/i });
  expect(send).toBeEnabled();
  fireEvent.click(send);

  await waitFor(() => expect(chatMocks.startRun).toHaveBeenCalledTimes(1));
  const request = chatMocks.startRun.mock.calls[0][0];
  expect(request.mediaIds).toEqual(['media-1']);
  expect(request.input).toBe('');
  expect(JSON.stringify(request)).not.toContain('blob:');
  // The sent message keeps its thumbnail; the composer is empty again.
  await waitFor(() => expect(screen.queryByRole('button', { name: 'Remove photo.png' })).not.toBeInTheDocument());
  expect(document.querySelector('.image-chip__name')?.textContent).toBe('photo.png');
});

test('a picture over the host limit is refused before any upload', async () => {
  render(<LariChat />);
  await waitFor(() => expect((screen.getByLabelText('Attach files', { selector: 'input' }) as HTMLInputElement).accept).toContain('image/png'));

  pick(png('big.png', 2_000_000));

  expect(await screen.findByText('big.png is larger than 1 MB.')).toBeInTheDocument();
  expect(uploadCalls()).toHaveLength(0);
});

test('the host refusals are explained: not an image, too small, and the quota', async () => {
  render(<LariChat />);
  await waitFor(() => expect((screen.getByLabelText('Attach files', { selector: 'input' }) as HTMLInputElement).accept).toContain('image/png'));

  chatMocks.uploadResponse = () => json({ code: 'image_type_not_supported' }, 415);
  pick(png('fake.png'));
  expect(await screen.findByText('fake.png is not a PNG, JPEG or WebP image.')).toBeInTheDocument();

  chatMocks.uploadResponse = () => json({ code: 'image_dimensions', minShortSide: 256, maxLongSide: 4096 }, 400);
  pick(png('tiny.png'));
  expect(await screen.findByText(/tiny\.png must be at least 256 px/)).toBeInTheDocument();

  chatMocks.uploadResponse = () => json({ code: 'user_media_quota_exceeded' }, 413);
  pick(png('late.png'));
  expect(await screen.findByText(/stored pictures are over the limit/)).toBeInTheDocument();
  expect(screen.queryByRole('button', { name: /^Remove / })).not.toBeInTheDocument();
});

test('only one picture per message, and a throttled upload shows the countdown', async () => {
  render(<LariChat />);
  await waitFor(() => expect((screen.getByLabelText('Attach files', { selector: 'input' }) as HTMLInputElement).accept).toContain('image/png'));
  pick(png());
  await screen.findByRole('button', { name: 'Remove photo.png' });

  pick(png('second.png'));
  expect(await screen.findByText('You can attach 1 picture per message.')).toBeInTheDocument();
  expect(uploadCalls()).toHaveLength(1);

  fireEvent.click(screen.getByRole('button', { name: 'Remove photo.png' }));
  chatMocks.uploadResponse = () => json({}, 429, { 'Retry-After': '30' });
  pick(png('third.png'));
  expect(await screen.findByText(/Too many uploads sent recently/)).toBeInTheDocument();
});

test('with picture upload off a picture is not sent to the media route', async () => {
  chatMocks.imageUpload = { enabled: false, maxBytes: null, contentTypes: null };
  chatMocks.apiFetch.mockImplementation(async (path: string) => {
    if (path === '/api/lari/chat/limits') return json({ inlineInputCharacters: 12000, maxInputCharacters: 100000, imageUpload: chatMocks.imageUpload });
    if (path === '/api/FileUpload/parse') return json({ fileName: 'photo.png', content: '', fileId: 'f1' });
    return json([]);
  });
  render(<LariChat />);
  await waitFor(() => expect(chatMocks.apiFetch).toHaveBeenCalledWith('/api/lari/chat/limits'));

  pick(png());

  await waitFor(() => expect(chatMocks.apiFetch.mock.calls.some(([path]) => path === '/api/FileUpload/parse')).toBe(true));
  expect(uploadCalls()).toHaveLength(0);
});

test('a picture refused for its size does not drop the other files of the selection', async () => {
  chatMocks.apiFetch.mockImplementation(async (path: string) => {
    if (path === '/api/lari/chat/limits') return json({ inlineInputCharacters: 12000, maxInputCharacters: 100000, imageUpload: chatMocks.imageUpload });
    if (path === '/api/FileUpload/parse') return json({ fileName: 'notes.txt', content: 'notes', fileId: 'f1' });
    return json([]);
  });
  render(<LariChat />);
  const input = screen.getByLabelText('Attach files', { selector: 'input' }) as HTMLInputElement;
  await waitFor(() => expect(input.accept).toContain('image/png'));

  fireEvent.change(input, { target: { files: [png('big.png', 2_000_000), new File(['notes'], 'notes.txt', { type: 'text/plain' })] } });

  expect(await screen.findByText('notes.txt')).toBeInTheDocument();
  expect(screen.getByText('big.png is larger than 1 MB.')).toBeInTheDocument();
});

test('the agent picker can be searched by name', async () => {
  chatMocks.apiFetch.mockImplementation(async (path: string) => {
    if (path === '/api/lari/agents') {
      return json([
        { id: 'a1', name: 'Billing helper', description: '', isDefault: false },
        { id: 'a2', name: 'Release writer', description: '', isDefault: false },
      ]);
    }
    if (path === '/api/lari/chat/limits') return json({ inlineInputCharacters: 12000, maxInputCharacters: 100000 });
    return json([]);
  });
  render(<LariChat />);
  const picker = await screen.findByRole('combobox', { name: 'Choose agent' });
  fireEvent.mouseDown(picker);
  await screen.findByRole('option', { name: 'Billing helper' });

  fireEvent.change(picker, { target: { value: 'release' } });

  expect(await screen.findByRole('option', { name: 'Release writer' })).toBeInTheDocument();
  expect(screen.queryByRole('option', { name: 'Billing helper' })).not.toBeInTheDocument();
});
