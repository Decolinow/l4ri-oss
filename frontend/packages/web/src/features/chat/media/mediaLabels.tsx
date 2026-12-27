import React, { createContext, ReactNode, useContext, useMemo } from 'react';
import { MediaAccessClient } from './mediaClient';
import type { MediaJobLabels } from './jobLabels';
import { msg } from '../../../i18n';

/**
 * Every string the media viewer shows. `{name}`, `{days}` and `{size}` are replaced when the text is used. A host overrides any
 * of them with `MediaViewerProvider` or the `labels` prop of `MediaViewer`.
 */
export interface MediaViewerLabels {
  loading: string;
  expired: string;
  deleted: string;
  error: string;
  retry: string;
  download: string;
  downloading: string;
  openFull: string;
  closeViewer: string;
  zoomIn: string;
  zoomOut: string;
  zoomFit: string;
  zoomLevel: string;
  expiresToday: string;
  expiresInOneDay: string;
  expiresInDays: string;
  imageAlt: string;
  videoLabel: string;
  audioLabel: string;
  fileLabel: string;
  downloadFailed: string;
  delete: string;
  deleteConfirm: string;
  deleteCancel: string;
  deleteFailed: string;
  /** Shown when the file was granted but this browser cannot play or show it; the download stays available. */
  unplayable: string;
  /** The name of the caption track in the player's captions menu. */
  captions: string;
}

export const defaultMediaViewerLabels: Readonly<MediaViewerLabels> = Object.freeze({
  loading: msg('Loading media'),
  expired: msg('This media has expired and is no longer available.'),
  deleted: msg('This media was deleted.'),
  error: msg('This media could not be loaded.'),
  retry: msg('Retry'),
  download: msg('Download'),
  downloading: msg('Preparing download'),
  openFull: msg('Open {name} full size'),
  closeViewer: msg('Close'),
  zoomIn: msg('Zoom in'),
  zoomOut: msg('Zoom out'),
  zoomFit: msg('Fit to window'),
  zoomLevel: msg('Zoom {size}'),
  expiresToday: msg('Expires today'),
  expiresInOneDay: msg('Expires in 1 day'),
  expiresInDays: msg('Expires in {days} days'),
  imageAlt: msg('Image {name}'),
  videoLabel: msg('Video {name}'),
  audioLabel: msg('Audio {name}'),
  fileLabel: msg('File {name}'),
  downloadFailed: msg('The download could not be started.'),
  delete: msg('Delete'),
  deleteConfirm: msg('Delete this media?'),
  deleteCancel: msg('Cancel'),
  deleteFailed: msg('Media could not be deleted.'),
  unplayable: msg('This media cannot be played in this browser. You can still download it.'),
  captions: msg('Captions'),
});

export function fillLabel(template: string, values: Record<string, string | number>): string {
  return template.replace(/\{(\w+)\}/g, (match, key: string) => (key in values ? String(values[key]) : match));
}

interface MediaViewerContextValue {
  labels: Partial<MediaViewerLabels>;
  jobLabels: Partial<MediaJobLabels>;
  client: MediaAccessClient | null;
}

const MediaViewerContext = createContext<MediaViewerContextValue>({ labels: {}, jobLabels: {}, client: null });

export interface MediaViewerProviderProps {
  /** Replaces any of the library strings for every viewer below, including the ones the chat renders. */
  labels?: Partial<MediaViewerLabels>;
  /** Replaces any string of the job progress card, including the names of the stages a host reports. */
  jobLabels?: Partial<MediaJobLabels>;
  /** Replaces the default client, which uses the signed-in session. */
  client?: MediaAccessClient;
  children: ReactNode;
}

export function MediaViewerProvider({ labels, jobLabels, client, children }: MediaViewerProviderProps) {
  const value = useMemo<MediaViewerContextValue>(() => ({ labels: labels ?? {}, jobLabels: jobLabels ?? {}, client: client ?? null }), [labels, jobLabels, client]);
  return <MediaViewerContext.Provider value={value}>{children}</MediaViewerContext.Provider>;
}

export function useMediaViewerContext(): MediaViewerContextValue {
  return useContext(MediaViewerContext);
}
