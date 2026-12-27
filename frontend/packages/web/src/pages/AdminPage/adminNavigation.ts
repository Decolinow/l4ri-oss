export type AdminTab =
  | 'settings'
  | 'users'
  | 'access-profiles'
  | 'agents'
  | 'budgets'
  | 'pricing'
  | 'tenants'
  | 'rag'
  | 'integrations'
  | 'skills'
  | 'prompts'
  | 'placeholders'
  | 'secrets'
  | 'whatsapp'
  | 'telegram'
  | 'home'
  | 'voice'
  | 'memory'
  | 'storage'
  | 'analytics'
  | 'security-audit';

export type SystemSubTab = 'settings' | 'regional' | 'context' | 'images' | 'plans' | 'status';

export const ADMIN_TABS: readonly AdminTab[] = [
  'settings', 'users', 'access-profiles', 'tenants', 'agents', 'budgets', 'pricing', 'rag', 'integrations', 'skills', 'prompts',
  'placeholders', 'secrets', 'whatsapp', 'telegram', 'home', 'voice', 'memory', 'storage', 'analytics', 'security-audit',
];

export function readAdminNavigation(): { tab: AdminTab; systemSubTab: SystemSubTab } {
  const pathTab = window.location.pathname.match(/^\/admin\/([^/]+)\/?$/)?.[1] ?? null;
  const queryTab = new URLSearchParams(window.location.search).get('tab');
  // On a screen's own address another `?tab=` is that screen's sub-tab (`/admin/whatsapp?tab=notices`).
  const rawTab = pathTab && ADMIN_TABS.includes(pathTab as AdminTab) && !ADMIN_TABS.includes(queryTab as AdminTab)
    ? pathTab
    : queryTab ?? pathTab;
  // Model pricing was merged into the single Pricing screen; its old address and tab keep working.
  const requestedTab = rawTab === 'model-pricing' ? 'pricing' : rawTab;
  if (requestedTab === 'regional' || requestedTab === 'context' || requestedTab === 'images' || requestedTab === 'plans' || requestedTab === 'status') {
    return { tab: 'settings', systemSubTab: requestedTab };
  }
  return {
    tab: ADMIN_TABS.includes(requestedTab as AdminTab)
      ? requestedTab as AdminTab
      : 'settings',
    systemSubTab: 'settings',
  };
}

export function writeAdminNavigation(tab: AdminTab, systemSubTab: SystemSubTab) {
  const url = new URL(window.location.href);
  url.pathname = '/admin';
  url.searchParams.set(
    'tab',
    tab === 'settings' && systemSubTab !== 'settings' ? systemSubTab : tab
  );
  window.history.pushState(null, '', `${url.pathname}?${url.searchParams.toString()}`);
}

export type SystemStatusView = 'status' | 'services' | 'operations' | 'storage' | 'modules';

const SYSTEM_STATUS_VIEWS: readonly SystemStatusView[] = ['status', 'services', 'operations', 'storage', 'modules'];

/** The open tab of System, Status (`?tab=status&view=status|services|operations|storage|modules`); anything else opens the overview. */
export function readSystemStatusView(): SystemStatusView {
  const view = new URLSearchParams(window.location.search).get('view');
  return SYSTEM_STATUS_VIEWS.find((candidate) => candidate === view) ?? 'status';
}

/** The module category the Modules tab is filtered on (`?category=`), or an empty string. */
export function readSystemStatusCategory(): string {
  return new URLSearchParams(window.location.search).get('category')?.trim() ?? '';
}

/** The address of a System status tab; the default tab keeps the plain `/admin?tab=status`. */
export function systemStatusViewPath(view: SystemStatusView, category?: string): string {
  if (view === 'status') return '/admin?tab=status';
  if (view !== 'modules') return `/admin?tab=status&view=${view}`;
  return category ? `/admin?tab=status&view=modules&category=${encodeURIComponent(category)}` : '/admin?tab=status&view=modules';
}

export type PricingView = 'prices' | 'overrides' | 'search' | 'how';

/** The open view of the Pricing screen (`?view=prices|overrides|search|how`); anything else opens the model prices. */
export function readPricingView(): PricingView {
  const view = new URLSearchParams(window.location.search).get('view');
  return view === 'overrides' || view === 'search' || view === 'how' ? view : 'prices';
}

/** The address of a Pricing view; the default view keeps the plain `/admin/pricing`. */
export function pricingViewPath(view: PricingView): string {
  return view === 'prices' ? '/admin/pricing' : `/admin/pricing?view=${view}`;
}

export type AgentsView = 'agents' | 'hierarchy' | 'problems';

/** The open view of the Agents screen (`?view=agents|hierarchy|problems`); anything else opens the agent list. */
export function readAgentsView(): AgentsView {
  const view = new URLSearchParams(window.location.search).get('view');
  return view === 'hierarchy' || view === 'problems' ? view : 'agents';
}

/** The address of an Agents view; the default view keeps the plain `/admin/agents`. */
export function agentsViewPath(view: AgentsView): string {
  return view === 'agents' ? '/admin/agents' : `/admin/agents?view=${view}`;
}

export type TenantsView = 'tenants' | 'access';

/** The open view of the Tenants screen (`?view=tenants|access`; `permissions` is accepted as an alias of `access`). */
export function readTenantsView(): TenantsView {
  const view = new URLSearchParams(window.location.search).get('view');
  return view === 'access' || view === 'permissions' ? 'access' : 'tenants';
}

/** The tenant the Access view is filtered on (`?tenant=`), or an empty string. */
export function readTenantsAccessTenant(): string {
  return new URLSearchParams(window.location.search).get('tenant')?.trim() ?? '';
}

/** The address of a Tenants view; the default view keeps the plain `/admin/tenants`. */
export function tenantsViewPath(view: TenantsView, tenantId?: string): string {
  if (view === 'tenants') return '/admin/tenants';
  return tenantId ? `/admin/tenants?view=access&tenant=${encodeURIComponent(tenantId)}` : '/admin/tenants?view=access';
}

export type RagView = 'collections' | 'policies' | 'graph';

/** What the Graph tab shows: a collection's documents and chunks, or the entity explorer of the whole tenant. */
export type RagGraphMode = 'documents' | 'entities';

export interface RagNavigation {
  view: RagView;
  /** The Graph tab's mode (`?mode=entities`; an `entity` parameter implies it). */
  graphMode: RagGraphMode;
  /** The collection of the Graph tab (`?collection=`); an empty string when none (or malformed). */
  collectionId: string;
  /** The document open in the Graph tab (`?document=`); an empty string when none (or malformed). */
  documentId: string;
  /** The chunk open in the Graph tab (`?chunk=`, a zero-based index); null when none (or malformed). */
  chunkIndex: number | null;
  /** The entity open in the Entities mode (`?entity=`); an empty string when none (or malformed). */
  entityId: string;
}

const GUID_PATTERN = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

const NO_GRAPH_SELECTION = { graphMode: 'documents', collectionId: '', documentId: '', chunkIndex: null, entityId: '' } as const;

/** An entity id from the address: at most 200 characters and no control characters, else an empty string. */
function cleanEntityId(raw: string | null): string {
  const value = raw?.trim() ?? '';
  return value.length > 200 || [...value].some((char) => char.charCodeAt(0) < 32) ? '' : value;
}

/**
 * The open tab of the RAG screen and, for the Graph tab, its mode and selection
 * (`?view=policies`, `?view=graph&collection=&document=&chunk=` for the documents, `?view=graph&mode=entities&entity=` for the
 * entities). A malformed identifier or index is ignored; a document needs a collection and a chunk needs a document, so a lone
 * `document` or `chunk` parameter is dropped. Anything else opens Collections.
 */
export function readRagNavigation(): RagNavigation {
  const params = new URLSearchParams(window.location.search);
  const view = params.get('view');
  if (view === 'policies') return { view: 'policies', ...NO_GRAPH_SELECTION };
  if (view !== 'graph') return { view: 'collections', ...NO_GRAPH_SELECTION };
  const entityId = cleanEntityId(params.get('entity'));
  if (entityId || params.get('mode') === 'entities') return { view: 'graph', ...NO_GRAPH_SELECTION, graphMode: 'entities', entityId };
  const collection = params.get('collection')?.trim() ?? '';
  const collectionId = GUID_PATTERN.test(collection) ? collection.toLowerCase() : '';
  const document = params.get('document')?.trim() ?? '';
  const documentId = collectionId && GUID_PATTERN.test(document) ? document.toLowerCase() : '';
  const rawChunk = params.get('chunk')?.trim() ?? '';
  const chunkIndex = documentId && /^\d{1,6}$/.test(rawChunk) ? Number(rawChunk) : null;
  return { view: 'graph', graphMode: 'documents', collectionId, documentId, chunkIndex, entityId: '' };
}

/** The address of a RAG tab; the default tab keeps the plain `/admin/rag`. */
export function ragViewPath(
  view: RagView,
  params?: { collectionId?: string; documentId?: string; chunkIndex?: number | null; graphMode?: RagGraphMode; entityId?: string }
): string {
  if (view === 'collections') return '/admin/rag';
  if (view === 'policies') return '/admin/rag?view=policies';
  const query = new URLSearchParams({ view: 'graph' });
  if (params?.graphMode === 'entities' || params?.entityId) {
    query.set('mode', 'entities');
    if (params.entityId) query.set('entity', params.entityId);
    return `/admin/rag?${query.toString()}`;
  }
  if (params?.collectionId) {
    query.set('collection', params.collectionId);
    if (params.documentId) {
      query.set('document', params.documentId);
      if (params.chunkIndex !== undefined && params.chunkIndex !== null) query.set('chunk', String(params.chunkIndex));
    }
  }
  return `/admin/rag?${query.toString()}`;
}
