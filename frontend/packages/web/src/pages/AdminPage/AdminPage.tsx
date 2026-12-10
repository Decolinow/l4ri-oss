import React, { useCallback, useEffect, useMemo, useState } from 'react';
import { useAuth } from '../../app/AuthContext';
import { useApiRequest } from '../../hooks/useApiRequest';
import { AdminModalErrorProvider, LariErrorState, useAdminModalError } from '../../design-system/components';
import { LariPageHeader } from '../../design-system/layouts';
import { hasPermission, TENANTS_MANAGE_PERMISSION } from '../../features/admin/accessControl';
import { canOpenAdminTab, firstOpenableAdminTab, PERMISSIONS } from '../../features/admin/adminPermissions';
import { useCanUse } from '../../features/admin/useCanUse';
import { FrontendNavigationSidebar } from '../../app/frontend/FrontendNavigationSidebar';
import { FrontendHostProvider, useFrontendHost } from '../../app/frontend/frontendHostContext';
import { ADMIN_TAB_TITLES, applyLegacyAdminRedirect, resolveShellPath } from '../../app/frontend/adminFrontendRouteManifest';
import { createCoreFrontendModuleRegistry } from '../../app/frontend/coreFrontendModules';
import type { FrontendContext } from '../../app/frontend/frontendContracts';
import {
  AdminAgent,
  AdminBudget,
  AdminTool,
  ModuleCategory,
  ModuleStatus,
  RagCollection,
  SystemSettings,
  UserAccessProfile,
} from '../../types';
import { AdminPageContent } from './AdminPageContent';
import {
  pricingViewPath,
  agentsViewPath,
  readSystemStatusCategory,
  readSystemStatusView,
  systemStatusViewPath,
  type SystemStatusView,
  tenantsViewPath,
  readAgentsView,
  readTenantsView,
  readTenantsAccessTenant,
  type AgentsView,
  type TenantsView,
  readAdminNavigation,
  readPricingView,
  writeAdminNavigation,
  type AdminTab,
  type PricingView,
  type SystemSubTab,
} from './adminNavigation';
import { Alert, Flex, Space, Tag } from 'antd';
import { LariLoader } from '../../design-system/components/LariLoader';

export { readAdminNavigation, writeAdminNavigation } from './adminNavigation';

function adminPageTitle(tab: AdminTab, systemSubTab: SystemSubTab) {
  if (tab === 'settings') {
    if (systemSubTab === 'status') return 'System status';
    if (systemSubTab === 'context') return 'Context settings';
    if (systemSubTab === 'regional') return 'Regional settings';
    return ADMIN_TAB_TITLES.settings;
  }
  return ADMIN_TAB_TITLES[tab];
}

/** One sentence under the title that says what the screen is for. */
export function adminPageDescription(tab: AdminTab, systemSubTab: SystemSubTab): string {
  if (tab === 'settings') {
    if (systemSubTab === 'status') return 'The state of the install, the storage and health of its services, and, on the Modules tab, which modules are enabled for this tenant.';
    if (systemSubTab === 'context') return 'What the default agent is told about the workspace.';
    if (systemSubTab === 'regional') return 'Language, currency and time zone used to display values.';
    return 'Who can register, and the access new users start with.';
  }
  const descriptions: Record<Exclude<AdminTab, 'settings'>, string> = {
    users: 'People who can sign in to this tenant, and the access profiles each one holds.',
    'access-profiles': 'Named sets of permissions. A person holds one or more, and what they can do is everything their profiles allow.',
    agents: 'Agents the chat and the API can run, and how they delegate to each other.',
    budgets: 'Spending and token limits that stop runs when a period is used up.',
    pricing: 'The price in force for every model, where it comes from, and your own overrides of any table price.',
    tenants: 'Separate workspaces on this installation and who can reach them.',
    rag: 'Knowledge collections and the documents agents search.',
    integrations: 'API tools and MCP servers that agents can call.',
    skills: 'Reusable instructions an agent loads when a request matches.',
    prompts: 'Reusable prompt templates that agents and other prompts can include.',
    placeholders: 'Values that prompts can insert, such as the shop name.',
    secrets: 'Credentials stored encrypted. A value cannot be read back after saving.',
    memory: 'What agents may remember about users, how memories are ranked, and the memories saved so far.',
    storage: 'Which storage provider each kind of file uses.',
    analytics: 'Sessions, tokens and estimated cost per agent and per user.',
    'security-audit': 'Who changed what, and when.',
  };
  return descriptions[tab];
}

const MODULE_REQUIRED_CATEGORY_LABEL: Partial<Record<AdminTab, string>> = {
  rag: 'RAG needs a vector storage module. Enable one under System, Status, Modules to use it.',
  prompts: 'The Prompt catalog needs the Prompt Catalog module. Enable it under System, Status, Modules to use it.',
  storage: 'Storage needs a storage module. Enable one under System, Status, Modules to use it.',
};

function AdminNotificationStack({
  error,
  notice,
  noticeTone,
  onClearError,
  onClearNotice,
}: {
  error: string | null;
  notice: string | null;
  noticeTone: 'success' | 'info';
  onClearError: () => void;
  onClearNotice: () => void;
}) {
  const modalError = useAdminModalError();
  const visibleError = error && !modalError?.isModalOpen ? error : null;

  if (!visibleError && !notice) return null;

  return (
    <Space orientation="vertical" size="middle" aria-label="Notifications">
      {visibleError && (
        <Alert type="error" showIcon closable onClose={onClearError} title={visibleError} />
      )}
      {notice && (
        <Alert type={noticeTone} showIcon closable onClose={onClearNotice} title={notice} />
      )}
    </Space>
  );
}

export default function AdminPage({
  navigate,
}: {
  /** Kept for hosts that still pass it; the shell's "Back to home" is the one way out of the console. */
  onBack?: () => void;
  navigate?: (path: string) => void;
}) {
  const {
    profile,
  } = useAuth();
  const host = useFrontendHost();
  const [standalonePath, setStandalonePath] = useState(() => {
    // A bookmark of the removed Graph screen is rewritten to the RAG Graph tab before anything reads the address.
    applyLegacyAdminRedirect();
    return window.location.pathname.startsWith('/admin') ? resolveShellPath(window.location.pathname, window.location.search) : '/admin';
  });
  const initialNavigation = readAdminNavigation();
  const [tab, setTab] = useState<AdminTab>(initialNavigation.tab);
  // The first load skips the agent list when the Agents tab is open: that tab reads the list itself, so it is asked once, not twice.
  const tabRef = React.useRef(tab);
  tabRef.current = tab;
  const [systemSubTab, setSystemSubTab] = useState<SystemSubTab>(initialNavigation.systemSubTab);
  const [pricingView, setPricingView] = useState<PricingView>(readPricingView);
  const [agentsView, setAgentsView] = useState<AgentsView>(readAgentsView);
  const [systemStatusView, setSystemStatusView] = useState<SystemStatusView>(readSystemStatusView);
  const [systemStatusCategory, setSystemStatusCategory] = useState(readSystemStatusCategory);
  const [tenantsView, setTenantsView] = useState<TenantsView>(readTenantsView);
  const [tenantsAccessTenant, setTenantsAccessTenant] = useState<string>(readTenantsAccessTenant);
  // A key that remounts the RAG section so it reads a new address.
  const [ragResetKey, setRagResetKey] = useState(0);
  const [settings, setSettings] = useState<SystemSettings | null>(null);
  const [users, setUsers] = useState<UserAccessProfile[]>([]);
  // Users load lazily, so a count is only meaningful once a tab has actually fetched them.
  const [usersLoaded, setUsersLoaded] = useState(false);
  const handleUsersChange = useCallback((nextUsers: UserAccessProfile[]) => {
    setUsers(nextUsers);
    setUsersLoaded(true);
  }, []);
  const [agents, setAgents] = useState<AdminAgent[]>([]);
  const [tools, setTools] = useState<AdminTool[]>([]);
  const [budgets, setBudgets] = useState<AdminBudget[]>([]);
  const [budgetProgressRefreshKey, setBudgetProgressRefreshKey] = useState(0);
  const [ragCollections, setRagCollections] = useState<RagCollection[]>([]);
  const [modules, setModules] = useState<ModuleStatus[]>([]);
  const [isLoading, setIsLoading] = useState(true);
  const [notice, setNotice] = useState<string | null>(null);
  const [noticeTone, setNoticeTone] = useState<'success' | 'info'>('success');
  const [error, setError] = useState<string | null>(null);
  // A failed load replaces the section content, so an empty table is never shown after a failed request.
  const [adminFailure, setAdminFailure] = useState<{ error: unknown } | null>(null);
  const [tabFailure, setTabFailure] = useState<{ error: unknown } | null>(null);

  const requestJson = useApiRequest();
  const can = useCanUse();
  // What each load may ask for. A request the person is not allowed to make is not sent (it would only answer 403), and the
  // screens that need the data are not offered to them either.
  const canConfigure = can(PERMISSIONS.systemConfigure);
  const canManageAgents = can(PERMISSIONS.agentsManage);
  const canManageProfiles = can(PERMISSIONS.profilesManage);
  const canManageBilling = can(PERMISSIONS.billingManage);
  const canManageKnowledge = can(PERMISSIONS.knowledgeManage);
  const canViewStatus = can(PERMISSIONS.statusView) || canConfigure;

  useEffect(() => {
    const onPopState = () => {
      const next = readAdminNavigation();
      setTab(next.tab);
      setSystemSubTab(next.systemSubTab);
      setPricingView(readPricingView());
      setAgentsView(readAgentsView());
      setSystemStatusView(readSystemStatusView());
      setSystemStatusCategory(readSystemStatusCategory());
      setTenantsView(readTenantsView());
      setTenantsAccessTenant(readTenantsAccessTenant());
    };
    window.addEventListener('popstate', onPopState);
    return () => window.removeEventListener('popstate', onPopState);
  }, []);

  const navigateTab = useCallback((nextTab: AdminTab) => {
    setTab(nextTab);
    setPricingView('prices');
    setAgentsView('agents');
    setSystemStatusView('status');
    setSystemStatusCategory('');
    setTenantsView('tenants');
    setTenantsAccessTenant('');
    setRagResetKey((key) => key + 1);
    if (nextTab !== 'settings') setSystemSubTab('settings');
    const nextPath = nextTab === 'settings' ? '/admin' : `/admin/${nextTab}`;
    if (navigate) {
      navigate(nextPath);
    } else {
      writeAdminNavigation(nextTab, nextTab === 'settings' ? systemSubTab : 'settings');
    }
  }, [navigate, systemSubTab]);

  const navigateSystemSubTab = useCallback((nextSubTab: SystemSubTab) => {
    setTab('settings');
    setSystemSubTab(nextSubTab);
    // A System tab opens on its first view; the address `/admin?tab=status` carries no `view`.
    setSystemStatusView('status');
    setSystemStatusCategory('');
    if (navigate) {
      navigate(`/admin?tab=${encodeURIComponent(nextSubTab)}`);
    } else {
      writeAdminNavigation('settings', nextSubTab);
    }
  }, [navigate]);

  const navigatePricingView = useCallback((nextView: PricingView) => {
    setPricingView(nextView);
    const nextPath = pricingViewPath(nextView);
    if (navigate) {
      navigate(nextPath);
    } else {
      window.history.pushState(null, '', nextPath);
    }
  }, [navigate]);

  const navigateSystemStatusView = useCallback((nextView: SystemStatusView, category?: string) => {
    setSystemStatusView(nextView);
    setSystemStatusCategory(category ?? '');
    setTab('settings');
    setSystemSubTab('status');
    const nextPath = systemStatusViewPath(nextView, category);
    if (navigate) {
      navigate(nextPath);
    } else {
      window.history.pushState(null, '', nextPath);
    }
  }, [navigate]);

  const navigateAgentsView = useCallback((nextView: AgentsView) => {
    setAgentsView(nextView);
    const nextPath = agentsViewPath(nextView);
    if (navigate) {
      navigate(nextPath);
    } else {
      window.history.pushState(null, '', nextPath);
    }
  }, [navigate]);

  const navigateTenantsView = useCallback((nextView: TenantsView, tenantId?: string) => {
    setTenantsView(nextView);
    setTenantsAccessTenant(tenantId ?? '');
    const nextPath = tenantsViewPath(nextView, tenantId);
    if (navigate) {
      navigate(nextPath);
    } else {
      window.history.pushState(null, '', nextPath);
    }
  }, [navigate]);

  const handleBudgetsChange =useCallback((nextBudgets: AdminBudget[]) => {
    setBudgets(nextBudgets);
    setBudgetProgressRefreshKey((key) => key + 1);
  }, []);
  const adminRequestRef = React.useRef<AbortController | null>(null);
  const adminRequestIdRef = React.useRef(0);
  const tabRequestRef = React.useRef<AbortController | null>(null);
  const tabRequestIdRef = React.useRef(0);

  const loadAdmin = useCallback(async () => {
    adminRequestRef.current?.abort();
    const controller = new AbortController();
    const requestId = adminRequestIdRef.current + 1;
    adminRequestIdRef.current = requestId;
    adminRequestRef.current = controller;
    setIsLoading(true);
    setError(null);
    setAdminFailure(null);
    try {
      const [settingsData, modulesData, agentsData] = await Promise.all([
        canConfigure ? requestJson('/api/admin/settings', { signal: controller.signal }) : Promise.resolve(null),
        canConfigure ? requestJson('/api/admin/modules', { signal: controller.signal }) : Promise.resolve([]),
        // The agent list is context for the settings and the status screens; its absence is not a failure of the console.
        (canManageAgents || canConfigure) && tabRef.current !== 'agents'
          ? requestJson('/api/admin/agents', { signal: controller.signal }).catch((agentsError: unknown) => {
              if (canManageAgents) throw agentsError;
              return [];
            })
          : Promise.resolve(null),
      ]);
      if (controller.signal.aborted || requestId !== adminRequestIdRef.current) return;
      setSettings(settingsData);
      setModules(modulesData);
      if (agentsData !== null) setAgents(agentsData);
    } catch (loadError) {
      if (!controller.signal.aborted && requestId === adminRequestIdRef.current) {
        setAdminFailure({ error: loadError });
      }
    } finally {
      if (requestId === adminRequestIdRef.current) setIsLoading(false);
      if (adminRequestRef.current === controller) adminRequestRef.current = null;
    }
  }, [canConfigure, canManageAgents, requestJson]);

  useEffect(() => {
    loadAdmin();
    return () => adminRequestRef.current?.abort();
  }, [loadAdmin, profile?.tenantId]);

  const loadTabData = useCallback(async () => {
    const requiresUsers = tab === 'users' || tab === 'budgets' || (tab === 'settings' && systemSubTab === 'status');
    const requiresAgents = tab === 'agents' || tab === 'budgets' || (tab === 'settings' && systemSubTab === 'status');
    const requiresBudgets = tab === 'budgets' || (tab === 'settings' && systemSubTab === 'status');
    const requiresRagCollections = tab === 'agents' || (tab === 'settings' && systemSubTab === 'status');
    const requiresTools = tab === 'agents';
    if (!requiresUsers && !requiresAgents && !requiresBudgets && !requiresRagCollections && !requiresTools) {
      setTabFailure(null);
      return;
    }

    tabRequestRef.current?.abort();
    const controller = new AbortController();
    const requestId = tabRequestIdRef.current + 1;
    tabRequestIdRef.current = requestId;
    tabRequestRef.current = controller;
    const request = (path: string) => requestJson(path, { signal: controller.signal });
    // Asks only for what the person may read; the rest stays empty.
    const requestIf = (allowed: boolean, path: string, empty: unknown = []) => allowed ? request(path) : Promise.resolve(empty);

    try {
      if (tab === 'users') {
        const usersData = await request('/api/admin/users');
        if (controller.signal.aborted || requestId !== tabRequestIdRef.current) return;
        handleUsersChange(usersData);
      } else if (tab === 'agents') {
        // The tools are read by the Agents tab itself when it opens, so they are not asked here as well.
        const [agentsData, ragCollectionsData, usersData] = await Promise.all([
          request('/api/admin/agents'),
          requestIf(canManageKnowledge, '/api/admin/rag/collections'),
          requestIf(canManageProfiles, '/api/admin/users'),
        ]);
        if (controller.signal.aborted || requestId !== tabRequestIdRef.current) return;
        setAgents(agentsData);
        setRagCollections(ragCollectionsData);
        handleUsersChange(usersData);
      } else if (tab === 'budgets') {
        const [budgetsData, usersData, agentsData] = await Promise.all([
          request('/api/admin/budgets'),
          requestIf(canManageProfiles, '/api/admin/users'),
          requestIf(canManageAgents, '/api/admin/agents'),
        ]);
        if (controller.signal.aborted || requestId !== tabRequestIdRef.current) return;
        setBudgets(budgetsData);
        if (canManageProfiles) handleUsersChange(usersData);
        if (canManageAgents) setAgents(agentsData);
      } else if (tab === 'settings' && systemSubTab === 'status') {
        const [usersData, agentsData, budgetsData, ragCollectionsData] = await Promise.all([
          requestIf(canManageProfiles, '/api/admin/users'),
          requestIf(canManageAgents, '/api/admin/agents'),
          requestIf(canManageBilling, '/api/admin/budgets'),
          requestIf(canManageKnowledge, '/api/admin/rag/collections'),
        ]);
        if (controller.signal.aborted || requestId !== tabRequestIdRef.current) return;
        if (canManageProfiles) handleUsersChange(usersData);
        if (canManageAgents) setAgents(agentsData);
        if (canManageBilling) setBudgets(budgetsData);
        if (canManageKnowledge) setRagCollections(ragCollectionsData);
      }
      setTabFailure(null);
    } catch (loadError) {
      if (!controller.signal.aborted && requestId === tabRequestIdRef.current) {
        setTabFailure({ error: loadError });
      }
    } finally {
      if (tabRequestRef.current === controller) tabRequestRef.current = null;
    }
  }, [canManageAgents, canManageBilling, canManageKnowledge, canManageProfiles, handleUsersChange, requestJson, systemSubTab, tab]);

  useEffect(() => {
    setTabFailure(null);
  }, [tab, systemSubTab]);

  useEffect(() => {
    void loadTabData();
    return () => tabRequestRef.current?.abort();
  }, [loadTabData, profile?.tenantId]);

  const showNotice = (message: string) => {
    setNoticeTone('success');
    setNotice(message);
    window.setTimeout(() => setNotice(null), 2800);
  };

  const TAB_REQUIRED_CATEGORY: Partial<Record<AdminTab, ModuleCategory>> = useMemo(
    () => ({ rag: 'VectorStorage', storage: 'Storage', prompts: 'Prompts' }),
    []
  );

  const enabledModuleCategories = useMemo(
    () => new Set(modules.filter((m) => m.isEnabled).map((m) => m.category)),
    [modules]
  );
  const canManageTenants = hasPermission(profile?.permissions, TENANTS_MANAGE_PERMISSION);
  const standaloneRegistry = useMemo(() => createCoreFrontendModuleRegistry(), []);
  const standaloneContext = useMemo<FrontendContext>(() => ({
    tenantId: profile?.tenantId ?? null,
    roles: profile?.roles ?? ['Administrator'],
    permissions: profile?.permissions ?? ['lari.system.configure'],
    enabledBackendModules: modules.filter((module) => module.isEnabled).map((module) => module.name),
    featureFlags: {
      // Without lari.system.configure the module list is not readable: the categories are unknown, not off.
      'admin.category.VectorStorage': !canConfigure || enabledModuleCategories.has('VectorStorage'),
      'admin.category.Storage': !canConfigure || enabledModuleCategories.has('Storage'),
      'admin.category.Prompts': !canConfigure || enabledModuleCategories.has('Prompts'),
      'admin.category.GraphStorage': !canConfigure || enabledModuleCategories.has('GraphStorage'),
    },
  }), [canConfigure, enabledModuleCategories, modules, profile?.permissions, profile?.roles, profile?.tenantId]);
  const navigateStandalone = useCallback((nextPath: string) => {
    window.history.pushState(null, '', nextPath);
    setStandalonePath(resolveShellPath(window.location.pathname, window.location.search));
    window.dispatchEvent(new PopStateEvent('popstate'));
  }, []);
  // Reset tab if the current one becomes gated out by a category toggle. Wait
  // for the module list: while it is still loading no category is enabled yet,
  // which would bounce a hard load of /admin/rag or /admin/storage to /admin.
  useEffect(() => {
    // Without the permission to read the module list the categories are unknown: nothing is redirected on a guess.
    if (isLoading || !canConfigure) return;
    const requiredCategory = TAB_REQUIRED_CATEGORY[tab];
    if (requiredCategory && !enabledModuleCategories.has(requiredCategory)) {
      // Say why the link did not open the screen instead of silently showing System.
      setNoticeTone('info');
      setNotice(MODULE_REQUIRED_CATEGORY_LABEL[tab] ?? null);
      // The module list lives on the Modules tab of System status, filtered on the category the screen needs.
      navigateSystemStatusView('modules', requiredCategory);
    }
  }, [tab, enabledModuleCategories, TAB_REQUIRED_CATEGORY, navigateSystemStatusView, isLoading, canConfigure]);

  // A screen the person may not open is not shown: an explicit address (a stale link, a typed path) shows the permission-denied
  // state in place. Only the bare console address (System, when they cannot open it) and Tenants (its own, more specific
  // sentence) land on the first screen they may open.
  const roles = profile?.roles ?? ['Administrator'];
  const grantedPermissions = profile?.permissions ?? [];
  const mayOpenTab = canOpenAdminTab(tab, roles, grantedPermissions) || (tab === 'tenants' && canManageTenants);
  const landingTab = firstOpenableAdminTab(roles, grantedPermissions);
  const redirectsToLanding = !mayOpenTab && landingTab !== null && (tab === 'settings' || tab === 'tenants');
  useEffect(() => {
    if (isLoading || !redirectsToLanding || landingTab === null) return;
    if (tab === 'tenants') {
      setNoticeTone('info');
      setNotice('Tenants needs the tenant-management permission (lari.tenants.manage). Ask a platform administrator to open it.');
    }
    navigateTab(landingTab as AdminTab);
  }, [isLoading, landingTab, navigateTab, redirectsToLanding, tab]);

  // Inside System, Status needs the status permission and the other views the configure permission.
  useEffect(() => {
    if (isLoading || tab !== 'settings' || !mayOpenTab) return;
    if (!canConfigure && systemSubTab !== 'status' && canViewStatus) navigateSystemSubTab('status');
  }, [canConfigure, canViewStatus, isLoading, mayOpenTab, navigateSystemSubTab, systemSubTab, tab]);

  const stats = useMemo(
    () => ({
      users: users.length,
      activeUsers: users.filter((user) => user.isActive).length,
      agents: agents.filter((agent) => agent.isEnabled).length,
      budgets: budgets.filter((budget) => budget.isActive).length,
    }),
    [agents, budgets, users]
  );

  const pageTitle = adminPageTitle(tab, systemSubTab);
  useEffect(() => {
    const previous = document.title;
    document.title = `${pageTitle} · Lari.AI`;
    return () => { document.title = previous; };
  }, [pageTitle]);
  const navigationTrail = (host.registry ?? standaloneRegistry).getNavigationTrail(
    host.registry ? host.path : standalonePath,
    host.registry ? host.context : standaloneContext
  );
  // A system sub-view (regional, context, status) is a page under "System": link System and end on the view.
  const isSystemSubView = tab === 'settings' && systemSubTab !== 'settings';
  const breadcrumb = navigationTrail.length === 0
    ? undefined
    : isSystemSubView
      ? [...navigationTrail.slice(0, -1), { label: navigationTrail[navigationTrail.length - 1].label, path: '/admin', onClick: () => navigateSystemSubTab('settings') }, { label: pageTitle }]
      : navigationTrail;

  if (isLoading) {
    return <LariLoader variant="page" label="Loading admin console" />;
  }

  return (
    <Flex vertical gap="large" className="admin-page-shell">
      {!host.registry && (
        <aside aria-label="Standalone test navigation">
          <FrontendHostProvider value={{
            context: standaloneContext,
            path: standalonePath,
            registry: standaloneRegistry,
          }}>
            <FrontendNavigationSidebar navigate={navigateStandalone} collapseInactiveGroups={false} />
          </FrontendHostProvider>
        </aside>
      )}
      <LariPageHeader
        breadcrumb={breadcrumb}
        onNavigate={navigate ?? navigateStandalone}
        title={pageTitle}
        subtitle={adminPageDescription(tab, systemSubTab)}
        status={usersLoaded && tab === 'users'
          ? <Tag>{`${stats.activeUsers} active ${stats.activeUsers === 1 ? 'user' : 'users'}`}</Tag>
          : undefined}
      />

        <AdminModalErrorProvider error={error} onClear={() => setError(null)}>
          <AdminNotificationStack
            error={error}
            notice={notice}
            noticeTone={noticeTone}
            onClearError={() => setError(null)}
            onClearNotice={() => setNotice(null)}
          />
          {!mayOpenTab ? (
            redirectsToLanding ? null : (
              <LariErrorState
                variant="panel"
                cause="permission-denied"
                subject={adminPageTitle(tab, systemSubTab)}
              />
            )
          ) : adminFailure || tabFailure ? (
            <LariErrorState
              variant="panel"
              error={(adminFailure ?? tabFailure)?.error}
              subject={adminPageTitle(tab, systemSubTab)}
              retry={() => void (adminFailure ? loadAdmin() : loadTabData())}
            />
          ) : (
          <AdminPageContent
            tab={tab}
            systemSubTab={systemSubTab}
            settings={settings}
            users={users}
            agents={agents}
            tools={tools}
            budgets={budgets}
            budgetProgressRefreshKey={budgetProgressRefreshKey}
            ragCollections={ragCollections}
            modules={modules}
            currentUserId={profile?.userId}
            canManageTenants={canManageTenants}
            onSettingsChange={setSettings}
            onUsersChange={handleUsersChange}
            onAgentsChange={setAgents}
            onToolsChange={setTools}
            onBudgetsChange={handleBudgetsChange}
            onModulesChange={setModules}
            onNotice={showNotice}
            onError={setError}
            onNavigateSystemSubTab={navigateSystemSubTab}
            pricingView={pricingView}
            onNavigatePricingView={navigatePricingView}
            systemStatusView={systemStatusView}
            systemStatusCategory={systemStatusCategory}
            onNavigateSystemStatusView={navigateSystemStatusView}
            agentsView={agentsView}
            onNavigateAgentsView={navigateAgentsView}
            tenantsView={tenantsView}
            tenantsAccessTenant={tenantsAccessTenant}
            onNavigateTenantsView={navigateTenantsView}
            ragResetKey={ragResetKey}
            onNavigateRagPath={navigate}
            onNavigate={navigate ?? navigateStandalone}
          />
          )}
        </AdminModalErrorProvider>
    </Flex>
  );
}






