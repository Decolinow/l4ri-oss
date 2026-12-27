import { createContext, useCallback, useContext, useMemo } from 'react';
import type { ReactNode } from 'react';

/**
 * How a host lets a list keep its search, filter and page in the address bar, without tying the design system to a router. The host
 * hands over the current query string and a function that writes a new one; a router host reads `location.search` and calls
 * `navigate({ search }, { replace: true })`.
 */
export interface LariUrlState {
  /** The current query string, with or without the leading `?`. */
  search: string;
  /** Writes the next query string (without the leading `?`). Replace the history entry instead of pushing one per keystroke. */
  onSearchChange: (search: string) => void;
}

const UrlStateContext = createContext<LariUrlState | null>(null);

/** Gives the lists below it a place to keep their state in the URL; see the `stateKey` prop of `LariDataTable`. */
export function LariUrlStateProvider({ value, children }: { value: LariUrlState; children: ReactNode }) {
  return <UrlStateContext.Provider value={value}>{children}</UrlStateContext.Provider>;
}

/** The host's URL access, or `null` when no provider is above (a list then keeps its state in memory). */
export function useLariUrlState(): LariUrlState | null {
  return useContext(UrlStateContext);
}

export interface TableUrlState {
  query: string;
  chip: string | null;
  page: number;
  /** Writes the given parts in one URL update; `null` removes a part. */
  write: (changes: { query?: string | null; chip?: string | null; page?: number | null }) => void;
}

const SUFFIX = { query: 'q', chip: 'filter', page: 'page' } as const;

/** Reads and writes the search, filter and page of one list under the prefix `stateKey`; `null` without a key or a host. */
export function useTableUrlState(stateKey: string | undefined): TableUrlState | null {
  const host = useLariUrlState();
  const search = host?.search;
  const onSearchChange = host?.onSearchChange;
  const active = Boolean(stateKey && host);

  const write = useCallback<TableUrlState['write']>((changes) => {
    if (!stateKey || search === undefined || !onSearchChange) return;
    const params = new URLSearchParams(search);
    for (const part of ['query', 'chip', 'page'] as const) {
      if (!(part in changes)) continue;
      const value = changes[part];
      const name = `${stateKey}.${SUFFIX[part]}`;
      if (value === null || value === undefined || value === '' || (part === 'page' && value === 1)) params.delete(name);
      else params.set(name, String(value));
    }
    onSearchChange(params.toString());
  }, [onSearchChange, search, stateKey]);

  return useMemo(() => {
    if (!active || !stateKey || search === undefined) return null;
    const params = new URLSearchParams(search);
    const page = Number.parseInt(params.get(`${stateKey}.${SUFFIX.page}`) ?? '', 10);
    return {
      query: params.get(`${stateKey}.${SUFFIX.query}`) ?? '',
      chip: params.get(`${stateKey}.${SUFFIX.chip}`),
      page: Number.isFinite(page) && page > 1 ? page : 1,
      write,
    };
  }, [active, search, stateKey, write]);
}
