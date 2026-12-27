import React, { useCallback, useEffect, useState } from 'react';
import { Alert, Button, Popconfirm } from 'antd';
import { LariAdminCard } from '../../design-system/components/LariAdminCard';
import { LariSwitchRow } from '../../design-system/components/LariSwitchRow';
import { useFormatters } from '../../hooks/useFormatters';
import { t } from '../../i18n';

/** An item of `GET api/lari/memories`. */
interface Memory {
  id: string;
  excerpt: string;
  createdAt: string;
}

const BASE = '/api/lari/memories';
/** How many memories each step of the list shows. */
export const MEMORY_PAGE_SIZE = 20;
const MISSING = [404, 405, 501];

type ApiFetch = (url: string, init?: RequestInit) => Promise<Response>;

/** Preferences > Memory: a person reads, deletes, pauses and downloads what the assistant remembers about them. */
export function MyMemoriesCard({ apiFetch }: { apiFetch: ApiFetch }) {
  const { formatDate } = useFormatters();
  const [memories, setMemories] = useState<Memory[] | null>(null);
  const [absent, setAbsent] = useState(false);
  const [paused, setPaused] = useState<boolean | null>(null);
  const [shown, setShown] = useState(MEMORY_PAGE_SIZE);
  const [busy, setBusy] = useState(false);
  const [failure, setFailure] = useState<string | null>(null);

  const load = useCallback(async () => {
    try {
      const response = await apiFetch(BASE);
      if (MISSING.includes(response.status)) {
        setAbsent(true);
        return;
      }
      if (!response.ok) throw new Error(String(response.status));
      const body: unknown = await response.json();
      const items = Array.isArray(body) ? (body as Memory[]) : [];
      setMemories([...items].sort((a, b) => Date.parse(b.createdAt) - Date.parse(a.createdAt)));
    } catch {
      setFailure(t('Could not load your memories. Try again.'));
    }
    try {
      const response = await apiFetch(`${BASE}/choices`);
      if (!response.ok) return;
      const body = (await response.json()) as { paused?: unknown };
      if (typeof body.paused === 'boolean') setPaused(body.paused);
    } catch {
      // Without the current choice the switch is not offered.
    }
  }, [apiFetch]);

  useEffect(() => { void load(); }, [load]);

  const pause = async (next: boolean) => {
    setFailure(null);
    setPaused(next);
    try {
      const response = await apiFetch(`${BASE}/choices`, {
        method: 'PUT',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ paused: next }),
      });
      if (!response.ok) throw new Error(String(response.status));
    } catch {
      setPaused(!next);
      setFailure(t('Could not save your choices. Try again.'));
    }
  };

  const remove = async (id: string) => {
    setFailure(null);
    try {
      const response = await apiFetch(`${BASE}/${encodeURIComponent(id)}`, { method: 'DELETE' });
      // 404: already gone, which is what was asked.
      if (!response.ok && response.status !== 404) throw new Error(String(response.status));
      setMemories((current) => current?.filter((memory) => memory.id !== id) ?? null);
    } catch {
      setFailure(t('Could not delete the memory. Try again.'));
    }
  };

  const download = async () => {
    setBusy(true);
    setFailure(null);
    try {
      const response = await apiFetch('/api/lari/memories/export');
      if (!response.ok) throw new Error(String(response.status));
      const url = URL.createObjectURL(await response.blob());
      const link = document.createElement('a');
      link.href = url;
      link.download = 'my-memories.json';
      link.click();
      URL.revokeObjectURL(url);
    } catch {
      setFailure(t('Could not export your memories. Try again.'));
    } finally {
      setBusy(false);
    }
  };

  return (
    <LariAdminCard title={t('My memories')} description={t('What the agents remember about you. To keep one conversation out, use its menu in the chat.')}>
      {absent ? <p>{t('This server keeps no memory of you.')}</p> : (
        <>
          {paused !== null && (
            <LariSwitchRow
              label={t('Pause memory')}
              hint={t('While paused, nothing new is remembered and nothing remembered is used.')}
              checked={paused}
              onChange={(next) => void pause(next)}
            />
          )}
          {memories === null && !failure && <p role="status">{t('Loading...')}</p>}
          {memories?.length === 0 && <p>{t('Nothing is remembered about you yet.')}</p>}
          {memories !== null && memories.length > 0 && (
            <ul className="preferences-memories">
              {memories.slice(0, shown).map((memory) => (
                <li key={memory.id}>
                  <div>
                    {memory.excerpt}
                    <small>{formatDate(memory.createdAt)}</small>
                  </div>
                  <Popconfirm title={t('Delete this memory?')} okText={t('Delete')} cancelText={t('Cancel')} onConfirm={() => void remove(memory.id)}>
                    <Button danger aria-label={t('Delete memory: {text}', { text: memory.excerpt })}>{t('Delete')}</Button>
                  </Popconfirm>
                </li>
              ))}
            </ul>
          )}
          {memories !== null && memories.length > shown && (
            <Button onClick={() => setShown(shown + MEMORY_PAGE_SIZE)}>{t('Show more ({count} left)', { count: memories.length - shown })}</Button>
          )}
          <Button loading={busy} onClick={() => void download()}>{t('Export my memories')}</Button>
        </>
      )}
      {failure && <Alert className="preferences-page__notice" type="error" showIcon message={failure} role="alert" />}
    </LariAdminCard>
  );
}
