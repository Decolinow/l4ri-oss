import React, { useEffect, useMemo, useRef, useState } from 'react';
import { Input, Modal, Typography } from 'antd';
import { SearchOutlined } from '@ant-design/icons';
import { useAuth } from '../AuthContext';
import { canAccessAdmin } from '../../features/admin/accessControl';
import { useFrontendHost } from './frontendHostContext';
import { isPaletteShortcut, PALETTE_KIND_LABEL, rankPaletteEntries, type PaletteEntry } from './paletteEntries';
import { t } from '../../i18n';

const asList = (payload: unknown): Record<string, unknown>[] => (Array.isArray(payload)
  ? payload.filter((item): item is Record<string, unknown> => typeof item === 'object' && item !== null)
  : []);
const text = (value: unknown): string | undefined => (typeof value === 'string' && value.trim() ? value.trim() : undefined);

/**
 * Ctrl+K (Cmd+K) opens a search over the pages of the menu and, once the dialog is open, the agents, users and recent runs the person
 * can read. The lists load when the dialog opens and a list that fails to load is left out, so the pages always work.
 */
export function CommandPalette({ navigate }: { navigate: (path: string) => void }) {
  const { context, registry, path } = useFrontendHost();
  const { apiFetch, profile } = useAuth();
  const [open, setOpen] = useState(false);
  const [query, setQuery] = useState('');
  const [active, setActive] = useState(0);
  const [remote, setRemote] = useState<PaletteEntry[]>([]);
  const listRef = useRef<HTMLUListElement>(null);
  const isAdmin = canAccessAdmin(profile?.roles, profile?.permissions);

  useEffect(() => {
    const onKey = (event: KeyboardEvent) => {
      if (!isPaletteShortcut(event)) return;
      event.preventDefault();
      setOpen((current) => !current);
    };
    document.addEventListener('keydown', onKey);
    return () => document.removeEventListener('keydown', onKey);
  }, []);

  const pages = useMemo<PaletteEntry[]>(() => {
    if (!registry) return [];
    const routes = new Map(registry.getRoutes(context).map((route) => [route.id, route.path]));
    return registry.getNavigation(context).flatMap((group) => group.items.flatMap((item) => {
      const target = routes.get(item.routeId);
      if (!target || target.includes(':')) return [];
      const section = item.section ? group.sections.find((candidate) => candidate.id === item.section)?.label : undefined;
      return [{ id: `page:${item.id}`, kind: 'page' as const, label: t(item.label), hint: [group.label, section].flatMap((part) => (part ? [t(part)] : [])).join(' / '), path: target }];
    }));
  }, [registry, context, path]);

  useEffect(() => {
    if (!open) return undefined;
    setQuery('');
    setActive(0);
    let cancelled = false;
    const load = async (url: string) => {
      try {
        const response = await apiFetch(url);
        return response.ok ? await response.json() as unknown : null;
      } catch {
        return null;
      }
    };
    void (async () => {
      const [agents, users, runs] = await Promise.all([
        isAdmin ? load('/api/lari/agents') : null,
        isAdmin ? load('/api/admin/users') : null,
        load('/api/lari/runs?limit=8'),
      ]);
      if (cancelled) return;
      const entries: PaletteEntry[] = [];
      for (const agent of asList(agents)) {
        const name = text(agent.name);
        if (name) entries.push({ id: `agent:${String(agent.id)}`, kind: 'agent', label: name, hint: text(agent.description), path: '/admin/agents' });
      }
      for (const user of asList(users)) {
        const label = text(user.displayName) ?? text(user.name) ?? text(user.email);
        if (label) entries.push({ id: `user:${String(user.userId ?? user.id)}`, kind: 'user', label, hint: text(user.email), path: '/admin/users' });
      }
      const runItems = asList((runs as { items?: unknown } | null)?.items);
      for (const run of runItems) {
        const agent = run.agent as { name?: unknown } | null | undefined;
        const name = text(agent?.name) ?? text(run.agentName) ?? t('Run');
        entries.push({ id: `run:${String(run.runId)}`, kind: 'run', label: t('{name} run', { name }), hint: [text(run.state), text(run.summary)].filter(Boolean).join(' · '), path: `/runs/${encodeURIComponent(String(run.runId))}` });
      }
      setRemote(entries);
    })();
    return () => { cancelled = true; };
  }, [open, apiFetch, isAdmin]);

  const results = useMemo(() => rankPaletteEntries([...pages, ...remote], query), [pages, remote, query]);
  useEffect(() => { setActive(0); }, [query]);
  useEffect(() => {
    listRef.current?.querySelector('[aria-selected="true"]')?.scrollIntoView?.({ block: 'nearest' });
  }, [active]);

  const choose = (entry: PaletteEntry | undefined) => {
    if (!entry) return;
    setOpen(false);
    navigate(entry.path);
  };

  const onInputKey = (event: React.KeyboardEvent) => {
    if (event.key === 'ArrowDown') { event.preventDefault(); setActive((index) => Math.min(index + 1, results.length - 1)); }
    else if (event.key === 'ArrowUp') { event.preventDefault(); setActive((index) => Math.max(index - 1, 0)); }
    else if (event.key === 'Enter') { event.preventDefault(); choose(results[active]); }
  };

  return (
    <Modal
      open={open}
      onCancel={() => setOpen(false)}
      footer={null}
      closable={false}
      destroyOnHidden
      title={t('Go to')}
      className="command-palette"
    >
      <Input
        autoFocus
        allowClear
        prefix={<SearchOutlined aria-hidden />}
        placeholder={t('Search pages, agents, users and runs')}
        aria-label={t('Search pages, agents, users and runs')}
        role="combobox"
        aria-expanded
        aria-controls="command-palette-results"
        aria-activedescendant={results[active] ? `palette-${results[active].id}` : undefined}
        value={query}
        onChange={(event) => setQuery(event.target.value)}
        onKeyDown={onInputKey}
      />
      <ul id="command-palette-results" ref={listRef} role="listbox" aria-label={t('Results')} className="command-palette__list">
        {results.length === 0 && <li className="command-palette__empty" role="presentation">{t('Nothing matches "{query}".', { query: query.trim() })}</li>}
        {results.map((entry, index) => (
          <li
            key={entry.id}
            id={`palette-${entry.id}`}
            role="option"
            aria-selected={index === active}
            className={index === active ? 'command-palette__item command-palette__item--active' : 'command-palette__item'}
            onMouseMove={() => setActive(index)}
            onClick={() => choose(entry)}
          >
            <span>{entry.label}</span>
            <Typography.Text type="secondary" className="command-palette__hint">
              {t(PALETTE_KIND_LABEL[entry.kind])}{entry.hint ? ` · ${entry.hint}` : ''}
            </Typography.Text>
          </li>
        ))}
      </ul>
    </Modal>
  );
}

export default CommandPalette;
