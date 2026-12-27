import React, { createContext, useContext } from 'react';
import type { FrontendContext, LariChatOptions, LariNavigationOptions, RegisteredAdminPermissionGroup } from './frontendContracts';
import type { FrontendModuleRegistry } from './frontendModuleRegistry';

export interface FrontendHostState {
  context: FrontendContext;
  path: string;
  /** The host-owned registry is shared by the router and the menu renderer. */
  registry?: FrontendModuleRegistry;
  /**
   * The landing route the host chose (`LariApplication` `landingPath`) when it is registered and visible to the user.
   * Undefined when the host set none: the root address then opens the chat, as before.
   */
  homePath?: string;
  /** The host's navigation menu options (`LariApplication` `navigation`). */
  navigation?: LariNavigationOptions;
  /** The host's chat options (`LariApplication` `chat`). */
  chat?: LariChatOptions;
}

const FrontendHostContext = createContext<FrontendHostState | null>(null);

export function FrontendHostProvider({
  value,
  children,
}: {
  value: FrontendHostState;
  children: React.ReactNode;
}) {
  return <FrontendHostContext.Provider value={value}>{children}</FrontendHostContext.Provider>;
}

// Stable module-level fallback: consumers (e.g. FrontendNavigationSidebar) memoize on
// `context`/`path` identity, so a fresh object literal on every call would recompute
// those memos every render and loop forever outside a FrontendHostProvider.
const FALLBACK_CONTEXT: FrontendContext = {
  tenantId: null,
  roles: [],
  permissions: [],
  enabledBackendModules: [],
};

const NO_ADMIN_PERMISSION_GROUPS: readonly RegisteredAdminPermissionGroup[] = [];

export function useFrontendHost(): FrontendHostState {
  const value = useContext(FrontendHostContext);
  if (value) return value;

  // Shells can also be rendered in isolation by focused component tests.
  return {
    path: typeof window === 'undefined' ? '/' : window.location.pathname,
    context: FALLBACK_CONTEXT,
  };
}

/**
 * Public, module-safe portion of the host context. Extensions can read tenant,
 * roles and permissions without depending on the shell's auth implementation.
 */
export function useFrontendContext(): FrontendContext {
  return useFrontendHost().context;
}

/** Permission metadata from installed modules; a community-only host returns none. */
export function useRegisteredAdminPermissionGroups(): readonly RegisteredAdminPermissionGroup[] {
  return useFrontendHost().registry?.getAdminPermissionGroups() ?? NO_ADMIN_PERMISSION_GROUPS;
}
