import React, { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { Button } from 'antd';
import { AlertCircle, Clock, Download, FileText, Maximize2, RotateCcw, Trash2, ZoomIn, ZoomOut } from 'lucide-react';
import { MediaPart } from '../../../types';
import { LariModal } from '../../../design-system/components/LariModal';
import { MediaAccessClient, resolveMediaUrl } from './mediaClient';
import { defaultMediaViewerLabels, fillLabel, MediaViewerLabels, useMediaViewerContext } from './mediaLabels';
import { useMediaAccess } from './useMediaAccess';
import { useWasVisible } from './useWasVisible';
import './mediaViewer.css';
import { t, getLanguage } from '../../../i18n';

const DAY_MS = 24 * 60 * 60 * 1000;
const ZOOM_LEVELS = [1, 2, 3] as const;

export interface MediaViewerProps {
  part: MediaPart;
  /** Reads the short access. Defaults to the client of `MediaViewerProvider`. */
  client?: MediaAccessClient | null;
  /** Replaces library strings for this viewer, on top of the ones from `MediaViewerProvider`. */
  labels?: Partial<MediaViewerLabels>;
  /** The instant used to decide whether the part has expired; defaults to the current time. For tests and previews. */
  now?: number;
  /** Called after the server confirms deletion. */
  onDeleted?: (mediaId: string) => void;
  className?: string;
}

/** The part as the viewer sees it: a part past `expiresAt` is expired whatever its stored state says. */
function effectiveState(part: MediaPart, now: number): MediaPart['state'] {
  if (part.state !== 'available') return part.state;
  return Date.parse(part.expiresAt) <= now ? 'expired' : 'available';
}

function formatSize(bytes: number): string {
  if (!Number.isFinite(bytes) || bytes <= 0) return '';
  if (bytes < 1024) return `${bytes} B`;
  if (bytes < 1024 * 1024) return `${(bytes / 1024).toFixed(bytes < 10 * 1024 ? 1 : 0)} KB`;
  return `${(bytes / (1024 * 1024)).toFixed(bytes < 10 * 1024 * 1024 ? 1 : 0)} MB`;
}

function formatDuration(seconds: number | undefined): string {
  if (seconds === undefined) return '';
  const whole = Math.max(0, Math.round(seconds));
  return `${Math.floor(whole / 60)}:${String(whole % 60).padStart(2, '0')}`;
}

function expiryLabel(part: MediaPart, now: number, labels: MediaViewerLabels): string {
  const remaining = Date.parse(part.expiresAt) - now;
  if (remaining < DAY_MS) return labels.expiresToday;
  const days = Math.ceil(remaining / DAY_MS);
  return days === 1 ? labels.expiresInOneDay : fillLabel(labels.expiresInDays, { days });
}

function displayName(part: MediaPart): string {
  return part.fileName || t(part.kind.charAt(0).toUpperCase() + part.kind.slice(1));
}

function StateNotice({ icon, text, onRetry, retryLabel }: {
  icon: React.ReactNode;
  text: string;
  onRetry?: () => void;
  retryLabel?: string;
}) {
  return (
    <div className="lari-media__notice" role="status" aria-live="polite">
      <span className="lari-media__notice-icon" aria-hidden="true">{icon}</span>
      <span className="lari-media__notice-text">{text}</span>
      {onRetry && (
        <Button size="small" icon={<RotateCcw size={13} />} onClick={onRetry}>{retryLabel}</Button>
      )}
    </div>
  );
}

/** The image opened full size, with zoom. It asks for its own access, so a single-use one is never shared with the preview. */
function MediaLightbox({ part, client, labels, onClose }: {
  part: MediaPart;
  client: MediaAccessClient | null;
  labels: MediaViewerLabels;
  onClose: () => void;
}) {
  const access = useMediaAccess(client, part.mediaId, true);
  const [zoomIndex, setZoomIndex] = useState(0);
  const zoom = ZOOM_LEVELS[zoomIndex];
  const name = displayName(part);
  return (
    <LariModal title={name} onClose={onClose} wide className="lari-media-lightbox">
      <div className="lari-media-lightbox__toolbar" role="toolbar" aria-label={name}>
        <Button
          size="small"
          icon={<ZoomOut size={14} />}
          aria-label={labels.zoomOut}
          disabled={zoomIndex === 0}
          onClick={() => setZoomIndex((index) => Math.max(0, index - 1))}
        />
        <Button
          size="small"
          icon={<Maximize2 size={14} />}
          aria-label={labels.zoomFit}
          disabled={zoomIndex === 0}
          onClick={() => setZoomIndex(0)}
        />
        <Button
          size="small"
          icon={<ZoomIn size={14} />}
          aria-label={labels.zoomIn}
          disabled={zoomIndex === ZOOM_LEVELS.length - 1}
          onClick={() => setZoomIndex((index) => Math.min(ZOOM_LEVELS.length - 1, index + 1))}
        />
        <span className="lari-media-lightbox__zoom" aria-live="polite">
          {zoom === 1 ? labels.zoomFit : fillLabel(labels.zoomLevel, { size: `${zoom * 100}%` })}
        </span>
      </div>
      {access.phase === 'ready' && access.url ? (
        <div
          className="lari-media-lightbox__scroll"
          data-zoom={zoom}
          tabIndex={0}
          role="region"
          aria-label={fillLabel(labels.imageAlt, { name })}
        >
          <img
            className="lari-media-lightbox__image"
            src={access.url}
            alt={fillLabel(labels.imageAlt, { name })}
            onLoad={access.elementLoaded}
            onError={access.elementFailed}
          />
        </div>
      ) : access.phase === 'loading' ? (
        <StateNotice icon={<Clock size={16} />} text={labels.loading} />
      ) : (
        <StateNotice icon={<AlertCircle size={16} />} text={labels.error} onRetry={access.reload} retryLabel={labels.retry} />
      )}
    </LariModal>
  );
}

/**
 * One media file of a chat message: an image (opens full size with zoom), a video, an audio file or a file chip, with the states
 * loading, available, expired, deleted and error, an "expires in N days" label and a download button. It asks the client for a
 * short access and gives the URL to the element, because `<img>`, `<video>` and `<audio>` cannot send an `Authorization` header.
 */
export function MediaViewer({ part, client, labels: labelOverrides, now, onDeleted, className }: MediaViewerProps) {
  const context = useMediaViewerContext();
  const language = getLanguage();
  const labels = useMemo<MediaViewerLabels>(
    () => ({
      ...(Object.fromEntries(Object.entries(defaultMediaViewerLabels).map(([key, value]) => [key, t(value)])) as unknown as MediaViewerLabels),
      ...context.labels,
      ...labelOverrides,
    }),
    [context.labels, labelOverrides, language],
  );
  const effectiveClient = client === undefined ? context.client : client;
  const [clock] = useState(() => Date.now());
  const instant = now ?? clock;
  const [deletedId, setDeletedId] = useState<string | null>(null);
  const state = deletedId === part.mediaId ? 'deleted' : effectiveState(part, instant);
  const available = state === 'available';
  const name = displayName(part);
  const isFile = part.kind === 'file';

  // A history with many media must not ask for every access at once: the access is requested when the viewer is near the screen.
  const figureRef = useRef<HTMLElement | null>(null);
  const seen = useWasVisible(figureRef);

  // Files are not rendered by an element, so they need no access until the person downloads them.
  const access = useMediaAccess(effectiveClient, part.mediaId, available && seen && !isFile);
  const posterAccess = useMediaAccess(
    effectiveClient,
    part.posterMediaId ?? part.mediaId,
    available && seen && part.kind === 'video' && Boolean(part.posterMediaId),
  );
  const captionsAccess = useMediaAccess(
    effectiveClient,
    part.captionsMediaId ?? part.mediaId,
    available && seen && part.kind === 'video' && Boolean(part.captionsMediaId),
  );
  const [lightboxOpen, setLightboxOpen] = useState(false);
  const [downloadState, setDownloadState] = useState<'idle' | 'busy' | 'failed'>('idle');
  const [deleteOpen, setDeleteOpen] = useState(false);
  const [deleteState, setDeleteState] = useState<'idle' | 'busy' | 'failed'>('idle');
  const deleteAbortRef = useRef<AbortController | null>(null);
  const resumeAtRef = useRef(0);
  const mediaRef = useRef<HTMLVideoElement | HTMLAudioElement | null>(null);
  const downloadAbortRef = useRef<AbortController | null>(null);

  useEffect(() => () => { downloadAbortRef.current?.abort(); deleteAbortRef.current?.abort(); }, []);

  const handleMediaError = useCallback(() => {
    // The short access may have lapsed mid-playback: remember the position, ask again and resume there.
    resumeAtRef.current = mediaRef.current?.currentTime ?? 0;
    access.elementFailed();
  }, [access]);

  const handleLoadedMetadata = useCallback(() => {
    const element = mediaRef.current;
    if (element && resumeAtRef.current > 0) {
      element.currentTime = resumeAtRef.current;
      resumeAtRef.current = 0;
    }
    access.elementLoaded();
  }, [access]);

  const download = useCallback(async () => {
    if (!effectiveClient) {
      setDownloadState('failed');
      return;
    }
    downloadAbortRef.current?.abort();
    const controller = new AbortController();
    downloadAbortRef.current = controller;
    setDownloadState('busy');
    try {
      const grant = await effectiveClient.requestAccess(part.mediaId, 'attachment', controller.signal);
      const url = resolveMediaUrl(grant.url);
      if (!url) throw new Error('Unusable download URL');
      // The attachment disposition makes the browser save the file; the anchor keeps the page where it is.
      const anchor = document.createElement('a');
      anchor.href = url;
      anchor.download = part.fileName ?? '';
      anchor.rel = 'noopener noreferrer';
      anchor.hidden = true;
      document.body.appendChild(anchor);
      anchor.click();
      anchor.remove();
      setDownloadState('idle');
    } catch {
      if (!controller.signal.aborted) setDownloadState('failed');
    }
  }, [effectiveClient, part.mediaId, part.fileName]);

  const deleteMedia = async () => {
    if (!effectiveClient || deleteState === 'busy') return;
    const controller = new AbortController();
    deleteAbortRef.current = controller;
    setDeleteState('busy');
    try {
      await effectiveClient.deleteMedia(part.mediaId, controller.signal);
      if (controller.signal.aborted) return;
    } catch {
      if (!controller.signal.aborted) setDeleteState('failed');
      return;
    }
    setDeletedId(part.mediaId);
    setDeleteOpen(false);
    setLightboxOpen(false);
    setDeleteState('idle');
    onDeleted?.(part.mediaId);
  };
  const meta = [formatSize(part.sizeBytes), part.kind === 'video' || part.kind === 'audio' ? formatDuration(part.durationSeconds) : '']
    .filter(Boolean)
    .join(' · ');

  const details = [meta, available ? expiryLabel(part, instant, labels) : ''].filter(Boolean).join(' · ');
  // A part that could not be loaded offers Retry, not a download that would fail the same way.
  const canDownload = available && (isFile || access.phase === 'ready' || access.phase === 'unplayable');

  let stage: React.ReactNode;
  if (state === 'expired') {
    stage = <StateNotice icon={<Clock size={16} />} text={labels.expired} />;
  } else if (state === 'deleted') {
    stage = <StateNotice icon={<Trash2 size={16} />} text={labels.deleted} />;
  } else if (isFile) {
    stage = (
      <div className="lari-media__file" aria-label={fillLabel(labels.fileLabel, { name })}>
        <span className="lari-media__file-icon" aria-hidden="true"><FileText size={18} /></span>
        <span className="lari-media__file-name">{name}</span>
      </div>
    );
  } else if (access.phase === 'loading') {
    stage = <StateNotice icon={<Clock size={16} />} text={labels.loading} />;
  } else if (access.phase === 'expired') {
    stage = <StateNotice icon={<Clock size={16} />} text={labels.expired} />;
  } else if (access.phase === 'deleted') {
    stage = <StateNotice icon={<Trash2 size={16} />} text={labels.deleted} />;
  } else if (access.phase === 'unplayable') {
    stage = <StateNotice icon={<AlertCircle size={16} />} text={labels.unplayable} />;
  } else if (access.phase === 'error' || !access.url) {
    stage = <StateNotice icon={<AlertCircle size={16} />} text={labels.error} onRetry={access.reload} retryLabel={labels.retry} />;
  } else if (part.kind === 'image') {
    stage = (
      <button
        type="button"
        className="lari-media__image-button"
        aria-label={fillLabel(labels.openFull, { name })}
        aria-haspopup="dialog"
        onClick={() => setLightboxOpen(true)}
      >
        <img
          className="lari-media__image"
          src={access.url}
          alt={fillLabel(labels.imageAlt, { name })}
          width={part.width}
          height={part.height}
          loading="lazy"
          onLoad={access.elementLoaded}
          onError={access.elementFailed}
        />
      </button>
    );
  } else if (part.kind === 'video') {
    stage = (
      <video
        ref={mediaRef as React.Ref<HTMLVideoElement>}
        className="lari-media__video"
        src={access.url}
        poster={posterAccess.phase === 'ready' ? posterAccess.url : undefined}
        width={part.width}
        height={part.height}
        controls
        playsInline
        preload="metadata"
        aria-label={fillLabel(labels.videoLabel, { name })}
        onLoadedMetadata={handleLoadedMetadata}
        onError={handleMediaError}
      >
        {captionsAccess.phase === 'ready' && (
          <track kind="captions" src={captionsAccess.url} srcLang={part.captionsLanguage} label={labels.captions} default />
        )}
      </video>
    );
  } else {
    stage = (
      <audio
        ref={mediaRef as React.Ref<HTMLAudioElement>}
        className="lari-media__audio"
        src={access.url}
        controls
        preload="metadata"
        aria-label={fillLabel(labels.audioLabel, { name })}
        onLoadedMetadata={handleLoadedMetadata}
        onError={handleMediaError}
      />
    );
  }

  return (
    <figure
      ref={figureRef}
      className={className ? `lari-media ${className}` : 'lari-media'}
      data-kind={part.kind}
      data-state={state === 'available' ? access.phase === 'ready' || access.phase === 'unplayable' || isFile ? 'available' : access.phase : state}
    >
      <div className="lari-media__stage">{stage}</div>
      <figcaption className="lari-media__footer">
        <span className="lari-media__caption">
          {/* A file chip already shows its name. */}
          {!isFile && <span className="lari-media__name">{name}</span>}
          {details && <span className="lari-media__meta">{details}</span>}
        </span>
        {available && effectiveClient && (
          <Button size="small" icon={<Trash2 size={14} />} aria-label={`${labels.delete} ${name}`} onClick={() => { setDeleteState('idle'); setDeleteOpen(true); }}>
            {labels.delete}
          </Button>
        )}
        {canDownload && (
          <Button
            size="small"
            className="lari-media__download"
            icon={<Download size={14} />}
            loading={downloadState === 'busy'}
            aria-label={`${labels.download} ${name}`}
            onClick={() => void download()}
          >
            {labels.download}
          </Button>
        )}
      </figcaption>
      {downloadState === 'failed' && (
        <div className="lari-media__download-error" role="alert">{labels.downloadFailed}</div>
      )}
      {deleteOpen && (
        <LariModal title={labels.deleteConfirm} onClose={() => { if (deleteState !== 'busy') setDeleteOpen(false); }}>
          {deleteState === 'failed' && <div role="alert">{labels.deleteFailed}</div>}
          <Button disabled={deleteState === 'busy'} onClick={() => setDeleteOpen(false)}>{labels.deleteCancel}</Button>
          <Button danger loading={deleteState === 'busy'} onClick={() => void deleteMedia()}>{labels.delete}</Button>
        </LariModal>
      )}
      {lightboxOpen && part.kind === 'image' && (
        <MediaLightbox part={part} client={effectiveClient} labels={labels} onClose={() => setLightboxOpen(false)} />
      )}
    </figure>
  );
}
