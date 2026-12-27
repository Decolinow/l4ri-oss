import React, { useEffect, useState } from 'react';
import { RagSource } from '../../types';
import { LariExpandableCard } from '../../design-system/components/LariExpandableCard';
import { Button } from 'antd';
import { BookOutlined as BookOpen, DownloadOutlined } from '@ant-design/icons';
import { t, tn } from '../../i18n';

export type SourceFetcher = (path: string, init?: RequestInit) => Promise<Response>;

interface DownloadableSource {
  documentId: string;
  fileName: string;
}

/** Most documents one lookup request may ask about. */
const LOOKUP_BATCH = 100;

/**
 * The documents an answer retrieved passages from. Every one is listed by title; a download action appears only for those the
 * server says this person may download right now. Without a `fetcher` the list is titles only.
 */
export const RagSourcesView = ({ sources, fetcher }: { sources: RagSource[]; fetcher?: SourceFetcher }) => {
  const [isOpen, setIsOpen] = useState(false);
  const [downloadable, setDownloadable] = useState<ReadonlyMap<string, string>>(new Map());
  const [failedId, setFailedId] = useState<string | null>(null);
  const idKey = (sources ?? []).map((source) => source.documentId).join('|');

  // Asked each time the list is opened, so a changed setting shows without reloading the conversation.
  useEffect(() => {
    if (!isOpen || !fetcher || !idKey) return undefined;
    let active = true;
    const ids = idKey.split('|');
    const lookup = async () => {
      const found = new Map<string, string>();
      try {
        for (let start = 0; start < ids.length; start += LOOKUP_BATCH) {
          const response = await fetcher('/api/lari/knowledge/sources/lookup', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ documentIds: ids.slice(start, start + LOOKUP_BATCH) }),
          });
          if (!response.ok) break;
          const body = await response.json() as { sources?: DownloadableSource[] };
          body.sources?.forEach((source) => found.set(source.documentId.toLowerCase(), source.fileName));
        }
      } catch {
        // The sources stay listed by title when the lookup cannot be made.
      }
      if (active) setDownloadable(found);
    };
    void lookup();
    return () => { active = false; };
  }, [isOpen, fetcher, idKey]);

  if (!sources?.length) return null;

  const download = async (documentId: string, fileName: string) => {
    if (!fetcher) return;
    setFailedId(null);
    try {
      const response = await fetcher(`/api/lari/knowledge/documents/${encodeURIComponent(documentId)}/source`);
      if (!response.ok) throw new Error(String(response.status));
      const url = URL.createObjectURL(await response.blob());
      const anchor = document.createElement('a');
      anchor.href = url;
      anchor.download = fileName;
      anchor.click();
      URL.revokeObjectURL(url);
    } catch {
      setFailedId(documentId);
    }
  };

  return <div className="sources"><LariExpandableCard className="sources__card" title={tn(sources.length, '{count} source consulted', '{count} sources consulted')} icon={<BookOpen aria-hidden className="lari-u-font-size-14px" />} open={isOpen} onOpenChange={setIsOpen}>
    <div className="sources__list">
      {sources.map((source) => {
        const title = source.title || t('Untitled document');
        const fileName = downloadable.get(source.documentId.toLowerCase());
        return (
          <article key={source.documentId} className="source-card">
            <div className="source-card__header">
              <span>{title}</span>
              {fileName !== undefined && (
                <Button
                  type="link"
                  size="small"
                  icon={<DownloadOutlined aria-hidden />}
                  aria-label={t('Download {name}', { name: title })}
                  onClick={() => void download(source.documentId, fileName)}
                >
                  {t('Download')}
                </Button>
              )}
            </div>
            {failedId === source.documentId && <p role="alert">{t('This file could not be downloaded.')}</p>}
          </article>
        );
      })}
    </div>
  </LariExpandableCard></div>;
};
