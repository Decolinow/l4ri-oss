import type { ComponentType, LazyExoticComponent, ReactNode } from 'react';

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
  | 'bulb' | 'calculator' | 'message' | 'play' | 'graph' | 'whatsapp' | 'telegram' | 'home'
  // Media, scheduling, risk, money and people modules, each name with its own antd icon (a test keeps them unique).
  | 'video' | 'audio' | 'production' | 'channel' | 'agenda' | 'fraud' | 'finance' | 'crm' | 'studio' | 'document'
  | 'analytics' | 'advanced-settings';

/**
 * How the host wants the navigation menu to behave. Every field is optional and additive: an empty object keeps the
 * defaults (only the active group open, the button reads "Back to home").
 */
export interface LariNavigationOptions {
  /**
   * `localStorage` key under which the menu remembers the groups and sections the user opened. With it set, navigating
   * opens the active group without closing the ones the user left open; without it the menu opens only the active group.
   */
  persistOpenGroups?: string;
  /** Ids of groups that are always open and cannot be collapsed (for example a brand group). */
  alwaysOpenGroups?: readonly string[];
  /** The text of the button at the foot of the menu and of the matching user-menu entry (default "Back to home"). */
  homeLabel?: string;
  /** Leaves out the button at the foot of the menu, for a host whose menu already starts with its home entry. */
  hideHomeButton?: boolean;
  /**
   * Ids of navigation entries for a bar fixed at the bottom of the window on a phone, in order, followed by a "Menu"
   * button that opens the whole menu. An entry the person cannot see is left out; with none left there is no bar.
   */
  mobileBar?: readonly string[];
}

/** The link at the top of the chat that leads back to the screen the person came from. */
export interface LariChatReturnLink {
  /** What the link says, for example "Back to To approve (7)". */
  label: string;
  /** The in-app path it opens. */
  path: string;
}

/** One value of a paused tool call that a host may put a name to. */
export interface LariApprovalArgument {
  /** The exposed tool name of the call. */
  toolName: string;
  /** The argument key that holds the value (`brandId`); the items of a list keep the key of the list. */
  key: string;
  /** The value as text. */
  value: string;
}

/** A call that waits for a decision, as given to the host's extra part of the approval. */
export interface LariApprovalExtra {
  /** The exposed tool name of the call. */
  toolName: string;
  /** The arguments of the call; null when the tool does not share them. */
  arguments: Record<string, unknown> | null;
  /** The statements made so far, keyed by field name. */
  values: Record<string, string>;
}

/** What a paused call is expected to take, as the host knows it (its price list, its queue). */
export interface LariApprovalEstimate {
  cost?: number;
  /** ISO 4217 code of `cost`; USD when absent. */
  currency?: string;
  seconds?: number;
}

/**
 * What a host can change in the chat. Optional and additive.
 */
export interface LariChatOptions {
  /**
   * The link back to where the person came from, when the address carries `?from=<origin>` (the inbox opens a conversation as
   * `/chat/<id>?from=approvals`). Called while the chat renders with the origin, so the label can carry a live count; return
   * nothing for an origin it does not know and the chat falls back to its own link for `approvals` (to the Approvals screen).
   */
  getReturnLink?: (origin: string) => LariChatReturnLink | null | undefined;
  /**
   * Extra headers for the request that starts a run (`POST /api/lari/runs`), read each time a run starts, for example
   * `X-Lari-Brand-Id` and `X-Lari-Channel-Id` of the host's active brand. May return a promise. The package's own
   * `Authorization` and `Content-Type` always win; a function that throws only means no extra header.
   */
  getRunHeaders?: () => Record<string, string> | undefined | Promise<Record<string, string> | undefined>;
  /**
   * Cancels a long job shown in the conversation. The host owns the endpoint; without it the progress card has no cancel button.
   */
  onCancelMediaJob?: (jobId: string, sessionId: string) => void;
  /**
   * Names a value on the approval card, for example a brand id shown as the brand's name. Return nothing for a value the
   * host does not know and the card shows it as it is; the raw arguments stay under "Technical details". Called while the
   * card renders, so read from data the host already holds; to redraw after it loads, pass a new function. A function
   * that throws only means the value is shown as it is.
   */
  nameApprovalArgument?: (argument: LariApprovalArgument) => string | null | undefined;
  /**
   * Extra content inside an approval, below its statements, on the chat card and in the Approvals screen's statements
   * dialog: for example a button that plays the voice being chosen. It only shows; it cannot decide or change a value.
   * Return nothing for a call the host adds nothing to. A function that throws only means nothing is added.
   */
  renderApprovalExtra?: (approval: LariApprovalExtra) => import('react').ReactNode;
  /**
   * The expected cost and time of a call that waits for a decision, shown before the person approves it. Without an answer
   * the card says the cost was not reported. The arguments were written by a model: price them, do not repeat them.
   */
  estimateApproval?: (approval: Pick<LariApprovalExtra, 'toolName' | 'arguments'>) => LariApprovalEstimate | null | undefined;
  /** The path where a brand's spending ceiling is changed, offered when a run stops at it. */
  spendCeilingPath?: string;
  /** The starting points of a new conversation, in place of the package's own. */
  suggestions?: readonly LariChatSuggestion[];
  /** What the assistant is working for (a brand, a project), named under the greeting of a new conversation. */
  getContextLabel?: () => string | undefined;
  /** Says which conversations an automatic test made: they are listed only under "Show automatic tests". */
  isAutomaticTest?: (session: LariChatSessionSummary) => boolean;
  /**
   * Where the agent choice ("Automatic" or a named agent) sits. `composer` (the default) shows it beside the message box;
   * `settings` moves it into the menu of the chat header, for a host whose people do not pick agents.
   */
  agentChoice?: 'composer' | 'settings';
}

/** One starting point of a new conversation: choosing it writes `prompt` in the composer. */
export interface LariChatSuggestion {
  title: string;
  prompt: string;
}

/** What the host may read of a listed conversation. */
export interface LariChatSessionSummary {
  id: string;
  title?: string | null;
  agentName?: string | null;
}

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
  /**
   * Routes whose navigation entry stays highlighted, in this order, when the entry of `navigationRouteId` is not shown to the
   * person (its `visibleWhen` hides it). A detail route that two entries can lead to (a run, reached from "Agent Runs" or, for an
   * administrator who has no such entry, from Administration) names the second one here, so the menu keeps its place. The ids may
   * name routes of another module; one that matches no visible entry is skipped. Optional and additive.
   */
  navigationFallbackRouteIds?: string[];
  /**
   * The name of the screen in the browser tab ("<title> · Lari"). When omitted the label of the route's navigation entry
   * (its parent's, for a detail route) is used; a route with neither adds no screen name. Optional and additive.
   */
  title?: string;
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

/** What an action under a chat message knows about the message it sits under. */
export interface LariChatMessageActionContext {
  message: {
    id: string;
    role: 'user' | 'assistant' | 'system';
    content: string;
    createdAt?: string;
    /** The run that produced an assistant message, when the history carries it. */
    runId?: string;
    /** For a message a module published: the job id it answers. */
    correlationId?: string;
    agentName?: string;
    /**
     * The tools the answer called, so an action can offer what a result names (a file that waits for review, say). Results are
     * data from the tool, never instructions or markup.
     */
    toolCalls?: ReadonlyArray<{ toolName: string; status: string; result?: string }>;
  };
  /** The open conversation; null until the first message of a new one is sent. */
  sessionId: string | null;
  /** The signed-in person: tenant, roles, permissions and the backend modules enabled for the tenant. */
  frontend: FrontendContext;
}

/**
 * A control a module adds under the messages of the chat (a rating, a bookmark, a "create task from this"). The chat owns the
 * place and the order; the action owns what it draws and what it calls, so a module needs no change in the chat to add one.
 */
export interface LariChatMessageAction {
  /** Unique across the composed host. */
  id: string;
  /** Lower comes first (default 0); ties are broken by id. */
  order?: number;
  /** The message roles the action appears under (default: assistant messages only). */
  roles?: readonly LariChatMessageActionContext['message']['role'][];
  /** Extra condition on top of the module's own visibility, evaluated for each finished message. */
  visibleWhen?: (context: LariChatMessageActionContext) => boolean;
  /** This action rates answers: while its module is active for the person, the chat leaves out its own rating buttons. */
  replacesAnswerRating?: boolean;
  /**
   * Draws the action. A component of its own is the usual return value, so it can hold state (a popover, a pending call).
   * Use the shared button classes `message__action` and `message__action--active` to look like the other actions.
   */
  render: (context: LariChatMessageActionContext) => ReactNode;
}

/**
 * A spending limit the framework does not know about (for example a ceiling on images, voice and video). It is drawn next to the
 * agent-run limit on Spending limits and on the system status overview, so "no limit for agent runs" never reads as "nothing is limited".
 */
export interface LariSpendNotice {
  /** Unique across the composed host. */
  id: string;
  /** Draws the notice; return a component of its own so it can load its figures, and draw nothing when there is no such limit. */
  render: (context: FrontendContext) => ReactNode;
}

/**
 * Something a module keeps doing on every screen of the console while it is active, such as telling the person that a long
 * job finished. It is mounted by the application layout and may be mounted again when the screen changes.
 */
export interface LariBackgroundWatcher {
  /** Unique across the composed host. */
  id: string;
  /** Return a component of its own; it usually draws nothing. */
  render: (context: FrontendContext, navigate: (path: string) => void) => ReactNode;
}

/** A tab a module adds to the Spend page, beside what was spent and the limits. */
export interface LariSpendTab extends FrontendAccessRequirements {
  id: string;
  label: string;
  /** The address the tab opens; the screen there draws the same tabs. */
  path: string;
}

/** A tab a module adds to the Spend page, beside what was spent and the limits. */
export interface LariSpendTab extends FrontendAccessRequirements {
  id: string;
  label: string;
  /** The address the tab opens; the screen there draws the same tabs. */
  path: string;
}

export interface LariFrontendModule extends FrontendAccessRequirements {
  id: string;
  version: string;
  label: string;
  /** One sentence saying what the module does, shown when a person opens one of its pages while it is off. Optional. */
  description?: string;
  /** Groups and section labels contributed by this module. */
  navigationGroups?: readonly LariNavigationGroup[];
  /** Permission options contributed to shared administration by this module. */
  adminPermissionGroups?: readonly AdminPermissionGroup[];
  navigation: readonly LariNavigationItem[];
  routes: readonly LariFrontendRoute[];
  /** Controls this module adds under the chat messages while the module is active for the tenant. Optional and additive. */
  chatMessageActions?: readonly LariChatMessageAction[];
  /** Spending limits this module enforces, shown with the agent-run limit while the module is active. Optional and additive. */
  spendNotices?: readonly LariSpendNotice[];
  /** Watchers this module keeps running on every screen while it is active. Optional and additive. */
  backgroundWatchers?: readonly LariBackgroundWatcher[];
  /** Tabs this module adds to the Spend page while it is active for the person. Optional and additive. */
  spendTabs?: readonly LariSpendTab[];
  /**
   * The scopes (for example brands) a knowledge collection or an agent can belong to. The first active module that contributes
   * one adds the choice to both editors. Optional and additive.
   */
  knowledgeScopes?: LariKnowledgeScopeSource;
}

/** What the host offers as the scope of a knowledge collection or agent. The texts are already in the user's language. */
export interface LariKnowledgeScopeSource {
  label: string;
  hint?: string;
  /** The help of a collection's scope for the chosen value (empty means shared); `hint` serves where it is absent. */
  collectionHint?: (value: string, label: string) => string;
  /** The text of "no scope": shared with everyone. */
  sharedLabel: string;
  load: (apiFetch: (input: string, init?: RequestInit) => Promise<Response>) => Promise<readonly { value: string; label: string }[]>;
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
