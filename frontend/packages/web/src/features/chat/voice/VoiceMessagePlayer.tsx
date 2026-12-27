import React, { useContext, useMemo, useState } from 'react';
import { Play } from 'lucide-react';
import { t } from '../../../i18n';
import { createMediaAccessClient, MediaAccessError, resolveMediaUrl } from '../media/mediaClient';
import { VoiceContext } from './VoiceContext';
import type { ApiFetch, VoiceNote } from './voiceClient';
import './voice.css';

/** The player of a spoken message. Without the browser's own copy, the server's is asked for when the person wants to hear it. */
export function VoiceMessagePlayer({ note, apiFetch }: { note: VoiceNote; apiFetch?: ApiFetch }) {
  const voice = useContext(VoiceContext);
  const fetcher = apiFetch ?? voice?.apiFetch;
  const client = useMemo(() => (fetcher ? createMediaAccessClient(fetcher) : null), [fetcher]);
  const [url, setUrl] = useState<string | null>(null);
  const [error, setError] = useState<string | null>(null);
  const source = note.localUrl ?? url;

  if (source) return <audio className="voice-audio" controls src={source} aria-label={t('Recorded audio')} autoPlay={!note.localUrl} />;
  if (!note.audioMediaId || !client) return <p className="voice-note">{t('Spoken message. The audio was not kept.')}</p>;

  const load = async () => {
    setError(null);
    try {
      const access = await client.requestAccess(note.audioMediaId!, 'inline');
      setUrl(resolveMediaUrl(access.url));
    } catch (failure) {
      setError(failure instanceof MediaAccessError && failure.reason !== 'error'
        ? t('This audio was already deleted. The text of the message stays.')
        : t('The audio could not be loaded. Try again.'));
    }
  };

  return (
    <div>
      <button type="button" className="voice-button" onClick={() => void load()}>
        <Play size={14} aria-hidden />
        <span>{t('Hear the recording')}</span>
      </button>
      {error && <p className="voice-note" role="alert">{error}</p>}
    </div>
  );
}
