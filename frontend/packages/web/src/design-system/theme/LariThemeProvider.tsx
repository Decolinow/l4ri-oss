import React, { createContext, useContext, useEffect, useLayoutEffect, useMemo, useState } from 'react';
import { App as AntApp, ConfigProvider, theme as antdTheme } from 'antd';
import { createLariThemeConfig } from './lariThemeConfig';
import type { LariThemeMode } from './lariThemeConfig';
import { LariDensityContextProvider } from './LariDensity';
import type { LariDensityValue } from './LariDensity';

export type { LariThemeMode };

/** What the user chose: a fixed theme, or `system` to follow the operating system live. */
export type LariThemePreference = LariThemeMode | 'system';

interface LariThemeContextValue {
  /** The theme in effect (a `system` preference is already resolved). */
  mode: LariThemeMode;
  /** The stored choice, which can be `system`. */
  preference: LariThemePreference;
  toggleMode: () => void;
  /** Chooses a fixed theme. */
  setMode: (mode: LariThemeMode) => void;
  setPreference: (preference: LariThemePreference) => void;
}

const LariThemeContext = createContext<LariThemeContextValue | null>(null);

const STORAGE_KEY = 'lari.theme-mode';

function readStoredPreference(): LariThemePreference {
  try {
    const stored = window.localStorage.getItem(STORAGE_KEY);
    return stored === 'light' || stored === 'dark' ? stored : 'system';
  } catch {
    return 'system';
  }
}

function readSystemMode(): LariThemeMode {
  return window.matchMedia?.('(prefers-color-scheme: dark)').matches ? 'dark' : 'light';
}

/**
 * Paints the page itself. The antd CSS variables are declared on the `css-var` element of the
 * ConfigProvider (the `.ant-app` node), not on `:root`, so `body` cannot use
 * `var(--ant-color-bg-layout)`; `theme.useToken()` returns the resolved values instead.
 * Without this the page behind (or outside) the app layout is transparent: dark mode showed a
 * white page with near-invisible text unless an antd `Layout` happened to wrap the content.
 * It also switches `color-scheme` on the root so scrollbars and native controls follow the
 * theme, and restores everything it touched on unmount.
 */
function ThemeBase({ mode }: { mode: LariThemeMode }) {
  const { token } = antdTheme.useToken();
  const background = token.colorBgLayout;
  const color = token.colorText;

  useLayoutEffect(() => {
    const root = document.documentElement;
    const body = document.body;
    const previous = {
      scheme: root.style.colorScheme,
      background: body.style.backgroundColor,
      color: body.style.color,
      attribute: root.getAttribute('data-lari-theme'),
    };
    root.style.colorScheme = mode;
    root.setAttribute('data-lari-theme', mode);
    body.style.backgroundColor = background;
    body.style.color = color;
    return () => {
      root.style.colorScheme = previous.scheme;
      if (previous.attribute === null) root.removeAttribute('data-lari-theme');
      else root.setAttribute('data-lari-theme', previous.attribute);
      body.style.backgroundColor = previous.background;
      body.style.color = previous.color;
    };
  }, [mode, background, color]);

  return null;
}

export interface LariThemeProviderProps {
  /** Control height for the whole app: 40 px (default) or a compact 32 px. */
  density?: LariDensityValue;
  children: React.ReactNode;
}

/**
 * Compatibility entry point for the app while screens move to antd directly.
 * CSS variables are enabled because the remaining className-based screens
 * consume the same semantic tokens as Ant Design components.
 */
export function LariThemeProvider({ density = 'comfortable', children }: LariThemeProviderProps) {
  const [preference, setPreferenceState] = useState<LariThemePreference>(readStoredPreference);
  const [systemMode, setSystemMode] = useState<LariThemeMode>(readSystemMode);
  const mode: LariThemeMode = preference === 'system' ? systemMode : preference;

  // A `system` preference follows the operating system while the page is open.
  useEffect(() => {
    const query = window.matchMedia?.('(prefers-color-scheme: dark)');
    if (!query || preference !== 'system') return undefined;
    const onChange = () => setSystemMode(query.matches ? 'dark' : 'light');
    onChange();
    query.addEventListener?.('change', onChange);
    return () => query.removeEventListener?.('change', onChange);
  }, [preference]);

  // Only an explicit choice is stored; `system` is the absence of one, so the first visit never freezes the resolved value.
  useEffect(() => {
    try {
      if (preference === 'system') window.localStorage.removeItem(STORAGE_KEY);
      else window.localStorage.setItem(STORAGE_KEY, preference);
    } catch {
      // Without browser storage the choice still applies for this visit.
    }
  }, [preference]);

  const value = useMemo<LariThemeContextValue>(() => ({
    mode,
    preference,
    setMode: setPreferenceState,
    setPreference: setPreferenceState,
    toggleMode: () => setPreferenceState(mode === 'dark' ? 'light' : 'dark'),
  }), [mode, preference]);

  const theme = useMemo(() => createLariThemeConfig(mode, density), [mode, density]);

  return (
    <LariThemeContext.Provider value={value}>
      <ConfigProvider theme={theme}>
        <ThemeBase mode={mode} />
        <AntApp className={`lari-theme lari-theme--${mode}`}>
          <div className={`lari-theme-scope lari-theme-scope--${mode}`}>
            <LariDensityContextProvider value={density}>
              {children}
            </LariDensityContextProvider>
          </div>
        </AntApp>
      </ConfigProvider>
    </LariThemeContext.Provider>
  );
}

/** Like `useLariTheme`, but returns `null` outside a provider instead of throwing. */
export function useOptionalLariTheme() {
  return useContext(LariThemeContext);
}

export function useLariTheme() {
  const context = useContext(LariThemeContext);
  if (!context) {
    throw new Error('useLariTheme must be used inside LariThemeProvider.');
  }
  return context;
}
