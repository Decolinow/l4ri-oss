import { useContext, useEffect, useSyncExternalStore } from 'react';
import { authContextObject } from '../app/authContextObject';

/**
 * Money is kept in US dollars and shown in reais. The host that knows the price of the dollar registers where to read it (or
 * sets it); every screen then shows the reais and keeps the dollars for a tooltip. Without a rate the dollars are shown.
 */
type ApiFetch = (path: string, init?: RequestInit) => Promise<Response>;
type RateLoader = (apiFetch: ApiFetch) => Promise<number | null | undefined>;

/** How long a rate is reused: it is typed by an administrator and seldom changes. */
const RATE_TTL_MS = 5 * 60_000;

let rate: number | null = null;
let loader: RateLoader | null = null;
let loadedFor: ApiFetch | null = null;
let loadedAt = 0;
const listeners = new Set<() => void>();

export function setUsdToBrlRate(value: number | null | undefined): void {
  const next = typeof value === 'number' && Number.isFinite(value) && value > 0 ? value : null;
  if (next === rate) return;
  rate = next;
  listeners.forEach((listener) => listener());
}

export function getUsdToBrlRate(): number | null {
  return rate;
}

/** Where the reais per US dollar are read with the session of the person; call before rendering. */
export function registerUsdToBrlLoader(load: RateLoader | null): void {
  loader = load;
  loadedFor = null;
}

const subscribe = (listener: () => void) => {
  listeners.add(listener);
  return () => { listeners.delete(listener); };
};

/** The rate in force, read through the registered loader when there is a session. */
export function useUsdToBrlRate(): number | null {
  const apiFetch = (useContext(authContextObject) as { apiFetch?: ApiFetch } | null)?.apiFetch;
  useEffect(() => {
    if (!loader || !apiFetch || (loadedFor === apiFetch && Date.now() - loadedAt < RATE_TTL_MS)) return;
    loadedFor = apiFetch;
    loadedAt = Date.now();
    loader(apiFetch).then(setUsdToBrlRate, () => undefined);
  }, [apiFetch]);
  return useSyncExternalStore(subscribe, getUsdToBrlRate, getUsdToBrlRate);
}

/** True for a dollar amount that there is a rate for. */
export function showsInReais(currency: string | null | undefined, usdToBrl: number | null): usdToBrl is number {
  return usdToBrl !== null && currency?.trim().toUpperCase() === 'USD';
}
