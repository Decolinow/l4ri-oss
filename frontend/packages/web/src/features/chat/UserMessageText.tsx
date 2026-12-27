import React, { useCallback, useId, useMemo, useRef, useState } from 'react';
import { LariLoader } from '../../design-system/components/LariLoader';
import { FileText } from 'lucide-react';
import type { ChatMessage } from '../../types';
import { useFormatters } from '../../hooks/useFormatters';
import { MarkdownContent } from './MarkdownContent';
import {
  EXPANDED_WINDOW_CHARACTERS,
  LargeInputExpiredError,
  MARKDOWN_MAX_CHARACTERS,
  needsCollapse,
  previewOf,
  summarizeLargeInput,
  toLoadedLargeInput,
  windowOf,
  type LoadedLargeInput,
} from './longInput';
import { t } from '../../i18n';

/**
 * The text of a message the user sent. A short message reads as before. A long one is shown collapsed with "Show more", and
 * one the host saved as a file also carries a badge with the file name and size. When the history only holds the preview of such
 * a message, "Show more" reads the full text from the session instead of keeping it in the page.
 *
 * An expanded message puts at most `EXPANDED_WINDOW_CHARACTERS` characters into the page (one DOM node of millions of characters
 * would freeze the tab); the whole text stays available through "Download full text" and "Copy".
 */
export function UserMessageText({
  message,
  loadFullText,
  inlineThreshold,
}: {
  message: ChatMessage;
  /** Reads the full saved text of a message the host saved as a file (the bare text, or the host's whole answer). */
  loadFullText?: (fileId: string) => Promise<string | LoadedLargeInput>;
  /** The host's `InlineInputCharacters`, when it told the chat; a message sent in this tab is badged from it. */
  inlineThreshold?: number;
}) {
  const { formatNumber } = useFormatters();
  const bodyId = useId();
  // The summary scans the text for its lines and the collapse check looks at it: keep both from running again on every render of
  // a message that can be millions of characters long.
  const summary = useMemo(
    () => summarizeLargeInput(message, inlineThreshold),
    // eslint-disable-next-line react-hooks/exhaustive-deps
    [message.id, message.role, message.largeInput, message.content.length, inlineThreshold],
  );
  const [expanded, setExpanded] = useState(false);
  const [fullText, setFullText] = useState<string | null>(null);
  const [modified, setModified] = useState(false);
  const [loading, setLoading] = useState(false);
  const [failed, setFailed] = useState(false);
  const [expiredNow, setExpiredNow] = useState(false);
  const [status, setStatus] = useState<string | null>(null);
  const inFlight = useRef<Promise<LoadedLargeInput> | null>(null);

  // From the history the content is only the preview, so the full text has to be fetched; a message sent in this tab holds it.
  const remoteFileId = message.largeInput?.fileId && !message.largeInput.local ? message.largeInput.fileId : undefined;
  const expired = Boolean(message.largeInput?.expired) || expiredNow;
  const collapsible = useMemo(
    () => Boolean(remoteFileId) || needsCollapse(message.content),
    // eslint-disable-next-line react-hooks/exhaustive-deps
    [remoteFileId, message.id, message.content.length],
  );
  const fullyLoaded = !remoteFileId || fullText !== null;
  const fullContent = remoteFileId ? fullText : message.content;
  const expandedText = expanded && fullyLoaded && fullContent !== null ? windowOf(fullContent) : null;
  const shown = expandedText ?? previewOf(message.content);
  const cut = !expanded && shown.length < message.content.length;
  const windowed = expandedText !== null && fullContent !== null && expandedText.length < fullContent.length;

  // One read at a time: a second press while the first is pending joins it instead of fetching again.
  const load = useCallback((): Promise<LoadedLargeInput> => {
    if (inFlight.current) return inFlight.current;
    const request = (async () => {
      setLoading(true);
      setFailed(false);
      try {
        const loaded = toLoadedLargeInput(await loadFullText!(remoteFileId!));
        setFullText(loaded.text);
        setModified(Boolean(loaded.modifiedSinceSent));
        return loaded;
      } catch (error) {
        if (error instanceof LargeInputExpiredError) setExpiredNow(true);
        else setFailed(true);
        throw error;
      } finally {
        setLoading(false);
        inFlight.current = null;
      }
    })();
    inFlight.current = request;
    return request;
  }, [loadFullText, remoteFileId]);

  const canLoad = Boolean(remoteFileId && loadFullText && !expired);

  const toggle = () => {
    if (expanded) {
      // A failed read is forgotten with the collapse, so the next "Show more" starts clean.
      setExpanded(false);
      setFailed(false);
      return;
    }
    setExpanded(true);
    if (canLoad && fullText === null) load().catch(() => undefined);
  };

  const wholeText = async (): Promise<string> => {
    if (!remoteFileId) return message.content;
    if (fullText !== null) return fullText;
    return (await load()).text;
  };

  const download = async () => {
    try {
      const text = await wholeText();
      const url = URL.createObjectURL(new Blob([text], { type: 'text/plain;charset=utf-8' }));
      const link = document.createElement('a');
      link.href = url;
      link.download = summary?.fileName ?? 'message.txt';
      document.body.appendChild(link);
      link.click();
      link.remove();
      URL.revokeObjectURL(url);
    } catch {
      setStatus(t('The full text could not be downloaded.'));
    }
  };

  const copy = async () => {
    try {
      await navigator.clipboard.writeText(await wholeText());
      setStatus(t('Copied the full text.'));
    } catch {
      setStatus(t('The full text could not be copied.'));
    }
  };

  const useMarkdown = !collapsible || (expanded && fullyLoaded && fullContent !== null && fullContent.length <= MARKDOWN_MAX_CHARACTERS);
  const showActions = expanded && fullyLoaded && !expired && (summary !== null || windowed);

  return (
    <div className="user-text">
      {summary && (
        <div className="message__file-badge" role="note">
          <FileText size={14} strokeWidth={1.8} aria-hidden="true" />
          <span className="message__file-badge__title">
            {expired
              ? t('Saved as file, no longer available')
              : summary.delivery === 'PreviewOnly'
                ? t('Saved as file, agent saw only the start')
                : t('Saved as file')}
          </span>
          {summary.fileName && <span className="message__file-badge__name">{summary.fileName}</span>}
          <span className="message__file-badge__size">
            {t('{characters} characters · {lines} lines', { characters: formatNumber(summary.characters), lines: formatNumber(summary.lines) })}
          </span>
        </div>
      )}

      <div id={bodyId}>
        {useMarkdown ? (
          <MarkdownContent markdown={shown} />
        ) : (
          <div className={expanded ? 'user-text__plain' : 'user-text__plain user-text__plain--collapsed'}>
            {shown}
            {cut && <span aria-hidden="true">…</span>}
          </div>
        )}
      </div>

      {windowed && fullContent !== null && (
        <p className="user-text__state">
          {t('Showing the first {shown} of {total} characters. Download the full text to read the rest.', { shown: formatNumber(EXPANDED_WINDOW_CHARACTERS), total: formatNumber(fullContent.length) })}
        </p>
      )}
      {loading && <LariLoader variant="inline" label={t('Loading the full message…')} />}
      {failed && (
        <p className="user-text__state user-text__state--error" role="alert">
          {t('The full message could not be loaded.')}{' '}
          <button type="button" className="user-text__toggle" onClick={() => load().catch(() => undefined)}>
            {t('Retry')}
          </button>
        </p>
      )}
      {expanded && expired && (
        <p className="user-text__state" role="status">
          {t('The full text is no longer available: the saved file was removed after its retention period. Only the start of the message is shown.')}
        </p>
      )}
      {expanded && modified && (
        <p className="user-text__state" role="status">{t('This file was modified after it was sent.')}</p>
      )}
      {expanded && summary && fullyLoaded && !expired && (
        <p className="user-text__state">{t('Line endings are normalized and very long lines are wrapped in the saved file.')}</p>
      )}

      {(collapsible || showActions) && (
        <div className="user-text__actions">
          {collapsible && (
            <button
              type="button"
              className="user-text__toggle"
              onClick={toggle}
              aria-expanded={expanded}
              aria-controls={bodyId}
            >
              {expanded ? t('Show less') : t('Show more')}
            </button>
          )}
          {showActions && (
            <>
              <button type="button" className="user-text__toggle" onClick={() => void download()}>
                {t('Download full text')}
              </button>
              <button type="button" className="user-text__toggle" onClick={() => void copy()}>
                {t('Copy')}
              </button>
            </>
          )}
        </div>
      )}
      {status && <p className="user-text__state" role="status">{status}</p>}
    </div>
  );
}
