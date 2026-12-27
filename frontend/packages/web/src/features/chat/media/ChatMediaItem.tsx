import React, { useMemo } from 'react';
import { useAuth } from '../../../app/AuthContext';
import { MediaPart } from '../../../types';
import { createMediaAccessClient } from './mediaClient';
import { useMediaViewerContext } from './mediaLabels';
import { MediaViewer } from './MediaViewer';

/** A `media` timeline item in the chat: the viewer with the host's client when it set one, the signed-in session otherwise. */
export function ChatMediaItem({ part }: { part: MediaPart }) {
  const { apiFetch } = useAuth();
  const context = useMediaViewerContext();
  const sessionClient = useMemo(() => createMediaAccessClient(apiFetch), [apiFetch]);
  return <MediaViewer part={part} client={context.client ?? sessionClient} />;
}
