import type { ComponentType, LazyExoticComponent } from 'react';

/** Group names are owned by contributing modules, not by the shared shell. */
export type FrontendNavigationGroup = string;

export interface LariNavigationSection {
  id: string;
  label: string;
  order?: number;
  /** Optional landing page: when set, the section's breadcrumb entry links to it. */
  path?: string;
}

export interface LariNavigationGroup {
  id: FrontendNavigationGroup;
  label: string;
  order?: number;
  sections?: readonly LariNavigationSection[];
  /** Optional landing page: when set, the group's breadcrumb entry links to it. */
  path?: string;
  /**
   * When true and exactly one item of the group is visible to the user, the sidebar shows that item at the top level
   * (a leaf entry named by the item's own label) instead of a group heading with one child. With two or more visible
   * items the group is shown as usual. Optional and additive; the breadcrumb trail still names the group.
   */
  leafWhenSingle?: boolean;
}

/** Generic icon identifiers understood by the shared navigation component. */
export type FrontendNavigationIcon =
  | 'agent' | 'api' | 'app' | 'arrow-down' | 'arrow-up' | 'bank' | 'bell' | 'build' | 'building'
  | 'calendar' | 'chart' | 'check' | 'cloud' | 'credit-card' | 'currency'
  | 'database' | 'experiment' | 'image' | 'key' | 'lock' | 'palette'
  | 'person' | 'safety' | 'send' | 'settings' | 'tags' | 'team' | 'tool'
  | 'bulb' | 'calculator' | 'message' | 'play' | 'graph';

export interface FrontendContext {
  tenantId: string | null;
  /**
   * Tenant mode reported by the authentication status. The shell always sets it; it stays optional
   * so hosts and tests that build a context by hand keep compiling.
   */
  tenantMode?: 'SingleTenant' | 'MultiTenant';
  roles: readonly string[];
  permissions: readonly string[];
  enabledBackendModules: readonly string[];
  featureFlags?: Readonly<Record<string, boolean>>;
}

export type FrontendGate = (context: FrontendContext) => boolean;

/** A module-owned set of permission identifiers the shared admin UI may edit. */
export interface AdminPermissionGroup {
  /** Globally unique and stable within the composed host. */
  id: string;
  label: string;
  permissions: readonly string[];
  order?: number;
}

export interface RegisteredAdminPermissionGroup extends AdminPermissionGroup {
  moduleId: string;
}

export interface FrontendAccessRequirements {
  requiredPermissions?: readonly string[];
  requiredBackendModule?: string;
  visibleWhen?: FrontendGate;
}

export interface FrontendScreenProps {
  context: FrontendContext;
  params: Readonly<Record<string, string>>;
  /**
   * Host-owned navigation keeps packages independent from the router library. `replace` swaps the current history entry instead
   * of adding one, for an address that only records where the screen already is (the chat putting a new conversation's id in it).
   */
  navigate: (path: string, options?: { replace?: boolean }) => void;
}

export type FrontendScreen =
  | ComponentType<FrontendScreenProps>
  | LazyExoticComponent<ComponentType<FrontendScreenProps>>;

export interface LariFrontendRoute extends FrontendAccessRequirements {
  id: string;
  path: string;
  screen: FrontendScreen;
  /**
   * How the shell frames this route. `workspace` renders the screen full-bleed
   * without the navigation sidebar and header (the chat canvas); `page` renders
   * it inside the shell with the sidebar, header and padded content area.
   * Optional and additive: when omitted, routes of the `core` module are
   * workspaces and every other module's routes are pages, as before.
   */
  layout?: 'workspace' | 'page';
  /**
   * The route of the same module whose navigation entry stays highlighted, and whose label ends the
   * navigation trail, while this route is active. Use it for detail routes (a run, a record) that
   * have no navigation entry of their own. Optional and additive.
   */
  navigationRouteId?: string;
}

/**
 * A count shown next to a navigation entry, for example how many items wait for a decision. It receives the same context
 * as `visibleWhen`; return `0`, `null` or `undefined` to show nothing. The sidebar calls it on every render, so keep it
 * cheap and free of side effects (read a value the host already holds).
 */
export type LariNavigationBadge = (context: FrontendContext) => number | null | undefined;

export interface LariNavigationItem extends FrontendAccessRequirements {
  id: string;
  label: string;
  group: FrontendNavigationGroup;
  routeId: string;
  order?: number;
  /** Optional second-level grouping used by large module navigation trees. */
  section?: string;
  /** A generic icon identifier; domain modules do not modify the shell icon map. */
  icon?: FrontendNavigationIcon;
  /**
   * Optional count badge. Shown when the function returns a number above zero (99 and above read "99+"); the entry's
   * accessible name then ends with the count, for example "To approve, 3". Optional and additive.
   */
  badge?: LariNavigationBadge;
}

export interface LariFrontendModule extends FrontendAccessRequirements {
  id: string;
  version: string;
  label: string;
  /** Groups and section labels contributed by this module. */
  navigationGroups?: readonly LariNavigationGroup[];
  /** Permission options contributed to shared administration by this module. */
  adminPermissionGroups?: readonly AdminPermissionGroup[];
  navigation: readonly LariNavigationItem[];
  routes: readonly LariFrontendRoute[];
}

export interface FrontendModuleRegistrationError {
  moduleId: string;
  message: string;
}

export interface RegisteredNavigationItem extends LariNavigationItem {
  moduleId: string;
}

export interface RegisteredNavigationGroup {
  id: FrontendNavigationGroup;
  label: string;
  order: number;
  sections: readonly LariNavigationSection[];
  path?: string;
  leafWhenSingle?: boolean;
  items: RegisteredNavigationItem[];
}

export interface RegisteredRoute extends LariFrontendRoute {
  moduleId: string;
}

/** One step of the trail to the active route; the last step has no `path` when it is the active page itself. */
export interface LariNavigationTrailItem {
  label: string;
  path?: string;
}

export interface ResolvedFrontendRoute {
  route: RegisteredRoute;
  params: Readonly<Record<string, string>>;
}
