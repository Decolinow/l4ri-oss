import React from 'react';
import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { MediaViewer } from '../../../../../dist/features/chat/media/MediaViewer.js';
import { MediaViewerProvider } from '../../../../../dist/features/chat/media/mediaLabels.js';
import { MediaAccessError } from '../../../../../dist/features/chat/media/mediaClient.js';

const NOW = Date.parse('2026-01-01T00:00:00Z');
const DAY = 24 * 60 * 60 * 1000;

const part = (overrides: Record<string, unknown> = {}) => ({
  mediaId: 'media-1',
  kind: 'image',
  contentType: 'image/png',
  sizeBytes: 2048,
  fileName: 'sunrise.png',
  width: 320,
  height: 200,
  expiresAt: new Date(NOW + 3 * DAY).toISOString(),
  state: 'available',
  ...overrides,
}) as never;

function makeClient(overrides: Record<string, unknown> = {}) {
  return {
    requestAccess: vi.fn(async (_id: string, disposition: string) => ({
      url: disposition === 'attachment' ? 'https://files.example/dl?x=1' : `https://files.example/${_id}?t=${Math.random()}`,
    })),
    deleteMedia: vi.fn(async () => undefined),
    ...overrides,
  };
}

beforeEach(() => { vi.restoreAllMocks(); });
afterEach(() => { vi.useRealTimers(); });

describe('MediaViewer states', () => {
  it('shows the loading state, then the image from a short access, with the expiry label', async () => {
    let release: (value: { url: string }) => void = () => undefined;
    const client = makeClient({ requestAccess: vi.fn(() => new Promise((resolve) => { release = resolve as never; })) });
    render(<MediaViewer part={part()} client={client as never} now={NOW} />);

    expect(screen.getByRole('status')).toHaveTextContent('Loading media');
    expect(client.requestAccess).toHaveBeenCalledWith('media-1', 'inline', expect.any(AbortSignal));

    await act(async () => release({ url: 'https://files.example/a.png' }));
    const image = await screen.findByAltText('Image sunrise.png');
    expect(image).toHaveAttribute('src', 'https://files.example/a.png');
    expect(screen.getByText('2.0 KB · Expires in 3 days')).toBeInTheDocument();
  });

  it('resolves a relative access URL against the API base and refuses other schemes', async () => {
    const relative = makeClient({ requestAccess: vi.fn(async () => ({ url: '/api/lari/media/media-1/content?token=abc' })) });
    const { unmount } = render(<MediaViewer part={part()} client={relative as never} now={NOW} />);
    const image = await screen.findByAltText('Image sunrise.png');
    expect(image.getAttribute('src')).toMatch(/^https?:\/\/[^/]+\/api\/lari\/media\/media-1\/content\?token=abc$/);
    unmount();

    const unsafe = makeClient({ requestAccess: vi.fn(async () => ({ url: 'javascript:alert(1)' })) });
    render(<MediaViewer part={part()} client={unsafe as never} now={NOW} />);
    expect(await screen.findByText('This media could not be loaded.')).toBeInTheDocument();
  });

  it('renders a video with controls, inline playback and metadata preloading, and its poster', async () => {
    const client = makeClient();
    const { container } = render(
      <MediaViewer
        part={part({ kind: 'video', contentType: 'video/mp4', fileName: 'clip.mp4', durationSeconds: 65, posterMediaId: 'poster-1' })}
        client={client as never}
        now={NOW}
      />,
    );
    await waitFor(() => expect(container.querySelector('video')).not.toBeNull());
    const video = container.querySelector('video')!;
    expect(video).toHaveAttribute('controls');
    expect(video).toHaveAttribute('playsinline');
    expect(video).toHaveAttribute('preload', 'metadata');
    expect(video).toHaveAttribute('aria-label', 'Video clip.mp4');
    expect(screen.getByText(/1:05/)).toBeInTheDocument();
    await waitFor(() => expect(video.getAttribute('poster')).toContain('poster-1'));
    expect(client.requestAccess).toHaveBeenCalledWith('poster-1', 'inline', expect.any(AbortSignal));
  });

  it('adds a captions track to a video that has a captions file, in the language of the part', async () => {
    const client = makeClient();
    const { container } = render(
      <MediaViewer
        part={part({ kind: 'video', contentType: 'video/mp4', fileName: 'clip.mp4', captionsMediaId: 'captions-1', captionsLanguage: 'pt-BR' })}
        client={client as never}
        now={NOW}
      />,
    );
    await waitFor(() => expect(container.querySelector('video track')).not.toBeNull());
    const track = container.querySelector('video track')!;
    expect(track).toHaveAttribute('kind', 'captions');
    expect(track).toHaveAttribute('srclang', 'pt-BR');
    expect(track).toHaveAttribute('label', 'Captions');
    expect(track.getAttribute('src')).toContain('captions-1');
    expect(client.requestAccess).toHaveBeenCalledWith('captions-1', 'inline', expect.any(AbortSignal));
  });

  it('asks for the access only when the viewer is near the screen', async () => {
    const callbacks: Array<(entries: Array<{ isIntersecting: boolean }>) => void> = [];
    class FakeObserver {
      constructor(callback: (entries: Array<{ isIntersecting: boolean }>) => void) { callbacks.push(callback); }
      observe() {}
      disconnect() {}
      unobserve() {}
    }
    vi.stubGlobal('IntersectionObserver', FakeObserver);
    try {
      const client = makeClient();
      render(<MediaViewer part={part()} client={client as never} now={NOW} />);
      expect(client.requestAccess).not.toHaveBeenCalled();
      act(() => callbacks.forEach((callback) => callback([{ isIntersecting: true }])));
      await waitFor(() => expect(client.requestAccess).toHaveBeenCalledTimes(1));
    } finally {
      vi.unstubAllGlobals();
    }
  });

  it('adds no captions track to a video without captions', async () => {
    const { container } = render(
      <MediaViewer part={part({ kind: 'video', contentType: 'video/mp4', fileName: 'clip.mp4' })} client={makeClient() as never} now={NOW} />,
    );
    await waitFor(() => expect(container.querySelector('video')).not.toBeNull());
    expect(container.querySelector('video track')).toBeNull();
  });

  it('renders audio with controls', async () => {
    const { container } = render(
      <MediaViewer part={part({ kind: 'audio', contentType: 'audio/mpeg', fileName: 'voice.mp3' })} client={makeClient() as never} now={NOW} />,
    );
    await waitFor(() => expect(container.querySelector('audio')).not.toBeNull());
    expect(container.querySelector('audio')).toHaveAttribute('controls');
    expect(container.querySelector('audio')).toHaveAttribute('aria-label', 'Audio voice.mp3');
  });

  it('shows a file as a chip without asking for access until it is downloaded', async () => {
    const client = makeClient();
    render(<MediaViewer part={part({ kind: 'file', contentType: 'application/pdf', fileName: 'report.pdf' })} client={client as never} now={NOW} />);
    expect(screen.getAllByText('report.pdf').length).toBeGreaterThan(0);
    expect(client.requestAccess).not.toHaveBeenCalled();
    expect(screen.getByRole('button', { name: 'Download report.pdf' })).toBeInTheDocument();
  });

  it('confirms deletion and shows the deleted state after the server succeeds', async () => {
    const client = makeClient();
    render(<MediaViewer part={part()} client={client as never} now={NOW} />);
    await screen.findByRole('button', { name: 'Delete sunrise.png' });
    fireEvent.click(screen.getByRole('button', { name: 'Delete sunrise.png' }));
    expect(client.deleteMedia).not.toHaveBeenCalled();
    const dialog = await screen.findByRole('dialog');
    fireEvent.click(within(dialog).getByRole('button', { name: 'Delete' }));
    await waitFor(() => expect(client.deleteMedia).toHaveBeenCalledWith('media-1', expect.any(AbortSignal)));
    await waitFor(() => expect(screen.getByRole('status')).toHaveTextContent('This media was deleted.'));
    expect(screen.queryByRole('button', { name: /Download/ })).toBeNull();
  });

  it('keeps media available and reports a failed deletion', async () => {
    const client = makeClient({ deleteMedia: vi.fn(async () => { throw new Error('offline'); }) });
    render(<MediaViewer part={part()} client={client as never} now={NOW} />);
    fireEvent.click(await screen.findByRole('button', { name: 'Delete sunrise.png' }));
    fireEvent.click(within(await screen.findByRole('dialog')).getByRole('button', { name: 'Delete' }));
    expect(await screen.findByRole('alert')).toHaveTextContent('Media could not be deleted.');
  });
  it('shows expired and deleted parts without asking for access or offering a download', () => {
    const client = makeClient();
    const { unmount } = render(<MediaViewer part={part({ state: 'expired' })} client={client as never} now={NOW} />);
    expect(screen.getByRole('status')).toHaveTextContent('This media has expired and is no longer available.');
    expect(screen.queryByRole('button', { name: /Download/ })).not.toBeInTheDocument();
    unmount();
    render(<MediaViewer part={part({ state: 'deleted' })} client={client as never} now={NOW} />);
    expect(screen.getByRole('status')).toHaveTextContent('This media was deleted.');
    expect(client.requestAccess).not.toHaveBeenCalled();
  });

  it('treats a part past its expiry date as expired even when it is stored as available', () => {
    const client = makeClient();
    render(<MediaViewer part={part({ expiresAt: new Date(NOW - 1000).toISOString() })} client={client as never} now={NOW} />);
    expect(screen.getByRole('status')).toHaveTextContent('expired');
    expect(client.requestAccess).not.toHaveBeenCalled();
  });

  it('maps HTTP 410 to expired and 404 to deleted', async () => {
    const gone = makeClient({ requestAccess: vi.fn(async () => { throw new MediaAccessError('expired', 410); }) });
    const { unmount } = render(<MediaViewer part={part()} client={gone as never} now={NOW} />);
    expect(await screen.findByText('This media has expired and is no longer available.')).toBeInTheDocument();
    unmount();
    const missing = makeClient({ requestAccess: vi.fn(async () => { throw new MediaAccessError('deleted', 404); }) });
    render(<MediaViewer part={part()} client={missing as never} now={NOW} />);
    expect(await screen.findByText('This media was deleted.')).toBeInTheDocument();
  });

  it('shows an error with Retry that asks for the access again', async () => {
    const requestAccess = vi.fn()
      .mockRejectedValueOnce(new MediaAccessError('error', 500))
      .mockResolvedValue({ url: 'https://files.example/ok.png' });
    render(<MediaViewer part={part()} client={makeClient({ requestAccess }) as never} now={NOW} />);
    const retry = await screen.findByRole('button', { name: 'Retry' });
    expect(screen.getByText('This media could not be loaded.')).toBeInTheDocument();
    fireEvent.click(retry);
    expect(await screen.findByAltText('Image sunrise.png')).toHaveAttribute('src', 'https://files.example/ok.png');
    expect(requestAccess).toHaveBeenCalledTimes(2);
  });

  it('asks again once when the element fails to load and shows the error after a second failure', async () => {
    const requestAccess = vi.fn(async () => ({ url: `https://files.example/x?t=${Math.random()}` }));
    render(<MediaViewer part={part()} client={makeClient({ requestAccess }) as never} now={NOW} />);
    fireEvent.error(await screen.findByAltText('Image sunrise.png'));
    await waitFor(() => expect(requestAccess).toHaveBeenCalledTimes(2));
    fireEvent.error(await screen.findByAltText('Image sunrise.png'));
    expect(await screen.findByText(/cannot be played in this browser/)).toBeInTheDocument();
    expect(requestAccess).toHaveBeenCalledTimes(2);
  });

  it('keeps the Download button when the element fails twice after the access was granted', async () => {
    const requestAccess = vi.fn(async () => ({ url: `https://files.example/x?t=${Math.random()}` }));
    const { container } = render(
      <MediaViewer part={part({ kind: 'video', contentType: 'video/x-unknown', fileName: 'clip.mkv' })} client={makeClient({ requestAccess }) as never} now={NOW} />,
    );
    await waitFor(() => expect(container.querySelector('video')).not.toBeNull());
    fireEvent.error(container.querySelector('video')!);
    await waitFor(() => expect(requestAccess).toHaveBeenCalledTimes(2));
    await waitFor(() => expect(container.querySelector('video')).not.toBeNull());
    fireEvent.error(container.querySelector('video')!);
    expect(await screen.findByText(/cannot be played in this browser/)).toBeInTheDocument();
    expect(screen.getByRole('button', { name: /Download/ })).toBeInTheDocument();
  });

it('offers no download for media that could not be loaded', async () => {    render(<MediaViewer part={part()} now={NOW} />);    await screen.findByText('This media could not be loaded.');    expect(screen.queryByRole('button', { name: /Download/ })).not.toBeInTheDocument();  });
  it('shows an error without a client', async () => {
    render(<MediaViewer part={part()} now={NOW} />);
    expect(await screen.findByText('This media could not be loaded.')).toBeInTheDocument();
  });
});

describe('MediaViewer labels', () => {
  it('lets the host replace strings through the prop and through the provider', async () => {
    const client = makeClient();
    const { unmount } = render(
      <MediaViewer part={part({ expiresAt: new Date(NOW + 2 * DAY).toISOString() })} client={client as never} now={NOW}
        labels={{ expiresInDays: 'Vence em {days} dias', download: 'Baixar' }} />,
    );
    expect(await screen.findByText(/Vence em 2 dias/)).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Baixar sunrise.png' })).toBeInTheDocument();
    unmount();

    render(
      <MediaViewerProvider labels={{ expired: 'Acabou o prazo.' }} client={client as never}>
        <MediaViewer part={part({ state: 'expired' })} now={NOW} />
      </MediaViewerProvider>,
    );
    expect(screen.getByRole('status')).toHaveTextContent('Acabou o prazo.');
  });

  it('says "today" and "1 day" near the end of the retention', async () => {
    const { unmount } = render(<MediaViewer part={part({ expiresAt: new Date(NOW + 3600_000).toISOString() })} client={makeClient() as never} now={NOW} />);
    expect(screen.getByText(/Expires today/)).toBeInTheDocument();
    unmount();
    render(<MediaViewer part={part({ expiresAt: new Date(NOW + DAY + 1000).toISOString() })} client={makeClient() as never} now={NOW} />);
    expect(screen.getByText(/Expires in 2 days/)).toBeInTheDocument();
  });
});

describe('MediaViewer download', () => {
  it('asks for an attachment access and follows it with an anchor', async () => {
    const client = makeClient();
    const clicks: Array<{ href: string; download: string }> = [];
    const click = vi.spyOn(HTMLAnchorElement.prototype, 'click').mockImplementation(function click(this: HTMLAnchorElement) {
      clicks.push({ href: this.href, download: this.download });
    });
    render(<MediaViewer part={part()} client={client as never} now={NOW} />);
    await screen.findByAltText('Image sunrise.png');
    fireEvent.click(screen.getByRole('button', { name: 'Download sunrise.png' }));
    await waitFor(() => expect(click).toHaveBeenCalledTimes(1));
    expect(client.requestAccess).toHaveBeenCalledWith('media-1', 'attachment', expect.any(AbortSignal));
    expect(clicks[0]).toEqual({ href: 'https://files.example/dl?x=1', download: 'sunrise.png' });
    expect(document.querySelector('a[download]')).toBeNull();
  });

  it('tells the person when the download could not start', async () => {
    const requestAccess = vi.fn(async (_id: string, disposition: string) => {
      if (disposition === 'attachment') throw new MediaAccessError('error', 500);
      return { url: 'https://files.example/a.png' };
    });
    render(<MediaViewer part={part()} client={makeClient({ requestAccess }) as never} now={NOW} />);
    await screen.findByAltText('Image sunrise.png');
    fireEvent.click(screen.getByRole('button', { name: 'Download sunrise.png' }));
    expect(await screen.findByRole('alert')).toHaveTextContent('The download could not be started.');
  });
});

describe('MediaViewer lightbox', () => {
  it('opens the image full size in a dialog with zoom controls and closes with Escape', async () => {
    const client = makeClient();
    render(<MediaViewer part={part()} client={client as never} now={NOW} />);
    const opener = await screen.findByRole('button', { name: 'Open sunrise.png full size' });
    expect(opener).toHaveAttribute('aria-haspopup', 'dialog');
    opener.focus();
    fireEvent.click(opener);

    const dialog = await screen.findByRole('dialog');
    const region = await within(dialog).findByRole('region', { name: 'Image sunrise.png' });
    expect(region).toHaveAttribute('tabindex', '0');
    expect(region).toHaveAttribute('data-zoom', '1');
    // The lightbox asks for its own access: the preview's one may be single-use.
    expect(client.requestAccess.mock.calls.filter(([, disposition]) => disposition === 'inline').length).toBe(2);

    expect(within(dialog).getByRole('button', { name: 'Zoom out' })).toBeDisabled();
    fireEvent.click(within(dialog).getByRole('button', { name: 'Zoom in' }));
    expect(region).toHaveAttribute('data-zoom', '2');
    expect(within(dialog).getByText('Zoom 200%')).toBeInTheDocument();
    fireEvent.click(within(dialog).getByRole('button', { name: 'Zoom in' }));
    expect(region).toHaveAttribute('data-zoom', '3');
    expect(within(dialog).getByRole('button', { name: 'Zoom in' })).toBeDisabled();
    fireEvent.click(within(dialog).getByRole('button', { name: 'Fit to window' }));
    expect(region).toHaveAttribute('data-zoom', '1');

    fireEvent.keyDown(dialog, { key: 'Escape', code: 'Escape' });
    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument());
    await waitFor(() => expect(document.activeElement).toBe(opener));
  });
});
