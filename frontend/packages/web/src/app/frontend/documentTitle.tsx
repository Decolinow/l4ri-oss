import React, { createContext, useContext, useEffect, useId, useMemo, useState } from 'react';
import type { FrontendContext } from './frontendContracts';
import type { FrontendModuleRegistry } from './frontendModuleRegistry';
import { t } from '../../i18n';

/** The default last part of the document title. A host replaces it with `LariApplication` `documentTitleBase`. */
export const DEFAULT_DOCUMENT_TITLE_BASE = 'Lari';

const TITLE_SEPARATOR = ' · ';

interface TitleSegmentActions {
  set: (id: string, text: string | null) => void;
  setScreen: (id: string, text: string | null) => void;
}

const SegmentActionsContext = createContext<TitleSegmentActions | null>(null);
const SegmentsContext = createContext<{ base: string; segments: readonly string[]; screen?: string }>({
  base: DEFAULT_DOCUMENT_TITLE_BASE,
  segments: [],
});

/**
 * The name of the screen in the browser tab for a path: the route's own `title`, else the label of its navigation entry
 * (a detail route has the one of its parent), else `undefined` (the title is then only the host's parts).
 */
export function resolveScreenTitle(
  registry: FrontendModuleRegistry,
  path: string,
  context: FrontendContext,
): string | undefined {
  const resolved = registry.resolveRoute(path, context);
  if (!resolved) return undefined;
  const explicit = resolved.route.title?.trim();
  if (explicit) return t(explicit);
  const trail = registry.getNavigationTrail(path, context);
  return trail.length > 0 ? t(trail[trail.length - 1].label) : undefined;
}

/** The map with the value of one caller set or removed; the same map when nothing changes. */
function withEntry(current: ReadonlyMap<string, string>, id: string, text: string | null): ReadonlyMap<string, string> {
  if ((current.get(id) ?? null) === text) return current;
  const next = new Map(current);
  // `Map.set` on an existing id keeps its position, so a changing value does not reorder the title.
  if (text === null) next.delete(id);
  else next.set(id, text);
  return next;
}

/**
 * Holds the parts of the browser tab title that a host adds between the screen and the base name (for example the brand
 * the user is working on). The title reads "<Screen> · <segments> · <base>".
 */
export function DocumentTitleProvider({ base = DEFAULT_DOCUMENT_TITLE_BASE, children }: { base?: string; children: React.ReactNode }) {
  const [segmentMap, setSegmentMap] = useState<ReadonlyMap<string, string>>(() => new Map());
  const [screenMap, setScreenMap] = useState<ReadonlyMap<string, string>>(() => new Map());
  const actions = useMemo<TitleSegmentActions>(() => ({
    set: (id, text) => setSegmentMap((current) => withEntry(current, id, text)),
    setScreen: (id, text) => setScreenMap((current) => withEntry(current, id, text)),
  }), []);
  const value = useMemo(() => ({
    base,
    segments: Array.from(segmentMap.values()),
    screen: Array.from(screenMap.values()).pop(),
  }), [base, segmentMap, screenMap]);
  return (
    <SegmentActionsContext.Provider value={actions}>
      <SegmentsContext.Provider value={value}>{children}</SegmentsContext.Provider>
    </SegmentActionsContext.Provider>
  );
}

/**
 * Adds one part to the browser tab title while the calling component is mounted, between the screen name and the base
 * name: a host component that knows the current brand calls `useDocumentTitleSegment(brand.name)` and the tab reads
 * "Reports · Northwind · Lari". An empty value adds nothing. Outside `LariApplication` it does nothing.
 */
export function useDocumentTitleSegment(text: string | null | undefined): void {
  const id = useId();
  const actions = useContext(SegmentActionsContext);
  const clean = text?.trim() || null;
  useEffect(() => {
    if (!actions) return undefined;
    actions.set(id, clean);
    return () => actions.set(id, null);
  }, [actions, clean, id]);
}

/**
 * Gives the screen its own name in the browser tab while the calling component is mounted, in place of the name of the
 * route or of its navigation entry: a detail screen calls `useDocumentTitleScreen(record.name)` and the tab reads
 * "Northwind · Lari". When several components call it, the one that mounted last wins. An empty value keeps the
 * default name. Outside `LariApplication` it does nothing.
 */
export function useDocumentTitleScreen(text: string | null | undefined): void {
  const id = useId();
  const actions = useContext(SegmentActionsContext);
  const clean = text?.trim() || null;
  useEffect(() => {
    if (!actions) return undefined;
    actions.setScreen(id, clean);
    return () => actions.setScreen(id, null);
  }, [actions, clean, id]);
}

/** Sets `document.title` for the active screen and puts the previous title back when the screen goes away. */
export function DocumentTitle({ screen }: { screen?: string }) {
  const { base, segments, screen: ownName } = useContext(SegmentsContext);
  const title = [ownName ?? screen?.trim(), ...segments, base].filter(Boolean).join(TITLE_SEPARATOR);
  useEffect(() => {
    const previous = document.title;
    document.title = title;
    return () => { document.title = previous; };
  }, [title]);
  return null;
}
