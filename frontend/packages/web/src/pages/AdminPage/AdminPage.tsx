import React, { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { useAuth } from '../../app/AuthContext';
import { useApiRequest } from '../../hooks/useApiRequest';
import { NoAccessReason } from '../../app/NoAccessReason';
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
import { Alert, Button, Flex, Space, Tag } from 'antd';
import { LariLoader } from '../../design-system/components/LariLoader';
import { LariPageSkeleton } from '../../design-system/components/LariPageSkeleton';
import { ADMIN_MODULES_KEY, sharedLoad, storeShared } from '../../services/http/sharedLoad';
import { msg, t, tn } from '../../i18n';
import { useShowTests } from '../../utils/showTests';
import { isTestName } from '../../utils/testData';

export { readAdminNavigation, writeAdminNavigation } from './adminNavigation';

function adminPageTitle(tab: AdminTab, systemSubTab: SystemSubTab) {
  if (tab === 'settings') {
    if (systemSubTab === 'status') return msg('System health');
    if (systemSubTab === 'context') return msg('Context settings');
    if (systemSubTab === 'regional') return msg('Regional settings');
    if (systemSubTab === 'images') return msg('Image settings');
    if (systemSubTab === 'plans') return msg('Plan limits');
    return ADMIN_TAB_TITLES.settings;
  }
  return ADMIN_TAB_TITLES[tab];
}

/** How long a success notice stays, long enough to read two sentences. */
const NOTICE_MILLISECONDS = 6000;

/** One sentence under the title that says what the screen is for. */
export function adminPageDescription(tab: AdminTab, systemSubTab: SystemSubTab): string {
  if (tab === 'settings') {
    if (systemSubTab === 'status') return msg('The state of the install, the storage and health of its services, and, on the Modules tab, which modules are enabled for this organization.');
    if (systemSubTab === 'context') return msg('What the default agent is told about the workspace.');
    if (systemSubTab === 'regional') return msg('Language, currency and time zone used to display values.');
    if (systemSubTab === 'images') return msg('How images attached to chat messages reach the agent, and which vision model describes them.');
    if (systemSubTab === 'plans') return msg('Defaults of every new plan in this organization.');
    return msg('Who can register and the access new users start with. The other tabs hold regional values, context, images, plan limits and status.');
  }
  const descriptions: Record<Exclude<AdminTab, 'settings'>, string> = {
    users: msg('People who can sign in to this organization, and the access profiles each one holds.'),
    'access-profiles': msg('Named sets of permissions. A person holds one or more, and what they can do is everything their profiles allow.'),
    agents: msg('Agents the chat and the API can run, and how they delegate to each other.'),
    budgets: msg('Spending and token limits that stop runs when a period is used up. What was already spent is in Analytics.'),
    pricing: msg('The price of each model, where it comes from, and your own overrides. These are prices, not what was spent.'),
    tenants: msg('Separate workspaces on this installation and who can reach them.'),
    rag: msg('Knowledge collections and the documents agents search.'),
    integrations: msg('API tools and MCP servers that agents can call.'),
    skills: msg('Reusable instructions an agent loads when a request matches.'),
    prompts: msg('Reusable prompt templates that agents and other prompts can include.'),
    placeholders: msg('Values that prompts can insert, such as the shop name.'),
    secrets: msg('Credentials stored encrypted. A value cannot be read back after saving.'),
    whatsapp: msg('Who may talk to Lari on WhatsApp, and how the channel is connected.'),
    telegram: msg('Which Telegram accounts are linked to which people.'),
    home: msg('Your Home Assistant: the connection, what each person may use, limits and history.'),
    voice: msg('Limits, engines and retention of voice, and where audio is processed.'),
    memory: msg('What agents may remember about users, how memories are ranked, and the memories saved so far.'),
    storage: msg('Which storage provider each kind of file uses.'),
    analytics: msg('What was spent on AI in the period, by model, agent and person. Estimated from the model prices.'),
    'security-audit': msg('Who changed what, and when.'),
  };
  return descriptions[tab];
}

const MODULE_REQUIRED_CATEGORY_LABEL: Partial<Record<AdminTab, string>> = {
  rag: msg(msg('RAG needs a vector storage module. Enable one under System, Status, Modules to use it.')),
  prompts: msg(msg('The Prompt catalog needs the Prompt Catalog module. Enable it under System, Status, Modules to use it.')),
  storage: msg(msg('Storage needs a storage module. Enable one under System, Status, Modules to use it.')),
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
    <Space orientation="vertical" size="middle" aria-label={t('Notifications')}>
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
  hideSubtitle = false,
}: {
  /** Hides the sentence under the title, for a host whose own chrome already says what the console is. */
  hideSubtitle?: boolean;
  /** Kept for hosts that still pass it; the shell's "Back to home" is the one way out of the console. */
  onBack?: () => void;
  navigate?: (path: string) => void;
}) {
  const {
    profile,
    apiFetch,
  } = useAuth();
  const host = useFrontendHost();
  const [standalonePath, setStandalonePath] = useState(() => {
    // A bookmark of the removed Graph screen is rewritten to the RAG Graph tab before anything reads the address.
    applyLegacyAdminRedirect();
    return window.location.pathname.startsWith('/admin') ? resolveShellPath(window.location.pathname, window.location.search) : '/admin';
  });
  const initialNavigation = readAdminNavigation();
  const [tab, setTab] = useState<AdminTab>(initialNavigation.tab);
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
  // Until the first answer a list is loading, not empty.
  const [agentsLoaded, setAgentsLoaded] = useState(false);
  const [budgetsLoaded, setBudgetsLoaded] = useState(false);
  const [tools, setTools] = useState<AdminTool[]>([]);
  const [budgets, setBudgets] = useState<AdminBudget[]>([]);
  const [budgetProgressRefreshKey, setBudgetProgressRefreshKey] = useState(0);
  const [ragCollections, setRagCollections] = useState<RagCollection[]>([]);
  const [modules, setModules] = useState<ModuleStatus[]>([]);
  const [isLoading, setIsLoading] = useState(true);
  const [notice, setNotice] = useState<string | null>(null);
  const noticeTimerRef = useRef<number | undefined>(undefined);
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
  // The tenant the settings were read for: they are read when a System screen opens, once per tenant.
  const settingsTenantRef = React.useRef<string | null>(null);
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
      // The module list says which screens exist, so it is the only thing every screen waits for. The navigation asks for
      // the same list, hence the shared read; its signal is not passed on, because another caller may be waiting for it.
      const modulesData = canConfigure
        ? await sharedLoad(apiFetch, ADMIN_MODULES_KEY, () => requestJson('/api/admin/modules') as Promise<ModuleStatus[]>)
        : [];
      if (controller.signal.aborted || requestId !== adminRequestIdRef.current) return;
      setModules(modulesData);
    } catch (loadError) {
      if (!controller.signal.aborted && requestId === adminRequestIdRef.current) {
        setAdminFailure({ error: loadError });
      }
    } finally {
      if (requestId === adminRequestIdRef.current) setIsLoading(false);
      if (adminRequestRef.current === controller) adminRequestRef.current = null;
    }
  }, [apiFetch, canConfigure, requestJson]);

  useEffect(() => {
    loadAdmin();
    return () => adminRequestRef.current?.abort();
  }, [loadAdmin, profile?.tenantId]);

  const loadTabData = useCallback(async () => {
    const tenantId = profile?.tenantId ?? '';
    const requiresSettings = tab === 'settings' && canConfigure && settingsTenantRef.current !== tenantId;
    const requiresUsers = tab === 'users' || tab === 'budgets' || (tab === 'settings' && systemSubTab === 'status');
    const requiresAgents = tab === 'agents' || tab === 'budgets'
      || (tab === 'settings' && (systemSubTab === 'status' || systemSubTab === 'settings'));
    const requiresBudgets = tab === 'budgets' || (tab === 'settings' && systemSubTab === 'status');
    const requiresRagCollections = tab === 'agents' || (tab === 'settings' && systemSubTab === 'status');
    const requiresTools = tab === 'agents';
    if (!requiresSettings && !requiresUsers && !requiresAgents && !requiresBudgets && !requiresRagCollections && !requiresTools) {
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
    const loadSettings = async () => {
      if (!requiresSettings) return;
      const settingsData = await request('/api/admin/settings');
      if (controller.signal.aborted || requestId !== tabRequestIdRef.current) return;
      settingsTenantRef.current = tenantId;
      setSettings(settingsData);
    };
    // The agent list is context for the settings screen; without the permission to manage agents its absence is not a failure.
    const loadSettingsAgents = async () => {
      if (!canManageAgents && !canConfigure) return;
      const agentsData = await request('/api/admin/agents').catch((agentsError: unknown) => {
        if (canManageAgents) throw agentsError;
        return [];
      });
      if (controller.signal.aborted || requestId !== tabRequestIdRef.current) return;
      setAgents(agentsData);
    };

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
        setAgentsLoaded(true);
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
        setBudgetsLoaded(true);
        if (canManageProfiles) handleUsersChange(usersData);
        if (canManageAgents) setAgents(agentsData);
      } else if (tab === 'settings' && systemSubTab === 'status') {
        const [usersData, agentsData, budgetsData, ragCollectionsData] = await Promise.all([
          requestIf(canManageProfiles, '/api/admin/users'),
          requestIf(canManageAgents, '/api/admin/agents'),
          requestIf(canManageBilling, '/api/admin/budgets'),
          requestIf(canManageKnowledge, '/api/admin/rag/collections'),
          loadSettings(),
        ]);
        if (controller.signal.aborted || requestId !== tabRequestIdRef.current) return;
        if (canManageProfiles) handleUsersChange(usersData);
        if (canManageAgents) setAgents(agentsData);
        if (canManageBilling) setBudgets(budgetsData);
        if (canManageKnowledge) setRagCollections(ragCollectionsData);
      } else if (tab === 'settings') {
        await Promise.all([loadSettings(), systemSubTab === 'settings' ? loadSettingsAgents() : Promise.resolve()]);
      }
      setTabFailure(null);
    } catch (loadError) {
      if (!controller.signal.aborted && requestId === tabRequestIdRef.current) {
        setTabFailure({ error: loadError });
      }
    } finally {
      if (tabRequestRef.current === controller) tabRequestRef.current = null;
    }
  }, [canConfigure, canManageAgents, canManageBilling, canManageKnowledge, canManageProfiles, handleUsersChange, profile?.tenantId, requestJson, systemSubTab, tab]);

  useEffect(() => {
    setTabFailure(null);
  }, [tab, systemSubTab]);

  useEffect(() => {
    void loadTabData();
    return () => tabRequestRef.current?.abort();
  }, [loadTabData]);

  const handleModulesChange = useCallback((nextModules: ModuleStatus[]) => {
    storeShared(apiFetch, ADMIN_MODULES_KEY, nextModules);
    setModules(nextModules);
  }, [apiFetch]);

  const showNotice = (message: string) => {
    setNoticeTone('success');
    setNotice(message);
    // A new notice restarts the time, so an older one cannot clear it early.
    window.clearTimeout(noticeTimerRef.current);
    noticeTimerRef.current = window.setTimeout(() => setNotice(null), NOTICE_MILLISECONDS);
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
      const requiredMessage = MODULE_REQUIRED_CATEGORY_LABEL[tab];
      setNotice(requiredMessage ? t(requiredMessage) : null);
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
      setNotice(t('Organizations needs the organization-management permission (lari.tenants.manage). Ask a platform administrator to open it.'));
    }
    navigateTab(landingTab as AdminTab);
  }, [isLoading, landingTab, navigateTab, redirectsToLanding, tab]);

  // Inside System, Status needs the status permission and the other views the configure permission.
  useEffect(() => {
    if (isLoading || tab !== 'settings' || !mayOpenTab) return;
    if (!canConfigure && systemSubTab !== 'status' && systemSubTab !== 'plans' && canViewStatus) navigateSystemSubTab('status');
  }, [canConfigure, canViewStatus, isLoading, mayOpenTab, navigateSystemSubTab, systemSubTab, tab]);

  const [showTests] = useShowTests();
  const [homeTabLabel, setHomeTabLabel] = useState<string>();
  const stats = useMemo(
    () => ({
      users: users.length,
      // The header counts the same people as the list: test accounts only while they are being shown.
      activeUsers: users.filter((user) => user.isActive && (showTests || !isTestName(user.displayName, user.userName))).length,
      agents: agents.filter((agent) => agent.isEnabled).length,
      budgets: budgets.filter((budget) => budget.isActive).length,
    }),
    [agents, budgets, showTests, users]
  );

  const trailOf = (path: string) => (host.registry ?? standaloneRegistry).getNavigationTrail(path, host.registry ? host.context : standaloneContext);
  const ownTrail = trailOf(host.registry ? host.path : standalonePath);
  // "Limits" is a tab of the Spend page and has no menu entry of its own for who opens "Spend": it keeps the header of that page.
  const navigationTrail = tab === 'budgets' && ownTrail.length === 0 ? trailOf('/admin/analytics') : ownTrail;
  // A system sub-view (regional, context, status) is a page under "System": link System and end on the view.
  const isSystemSubView = tab === 'settings' && systemSubTab !== 'settings';
  const translatedTrail = navigationTrail.map((item) => ({ ...item, label: t(item.label) }));
  // The screen is called what the host's menu calls it, so a renamed entry renames its title; a view under System keeps its own.
  const menuName = isSystemSubView ? undefined : translatedTrail[translatedTrail.length - 1]?.label;
  const pageTitle = menuName ?? t(adminPageTitle(tab, systemSubTab));
  useEffect(() => {
    const previous = document.title;
    document.title = `${pageTitle} · Lari.AI`;
    return () => { document.title = previous; };
  }, [pageTitle]);
  // The home page has its tabs inside: the trail ends at the open one instead of repeating the page ("Home / Home").
  const sections = translatedTrail.filter((step, index) => index === 0 || step.label !== translatedTrail[index - 1].label);
  const breadcrumb = translatedTrail.length === 0
    ? undefined
    : tab === 'home' && homeTabLabel
      ? [...sections, { label: homeTabLabel }]
    : isSystemSubView
      ? [...translatedTrail.slice(0, -1), { label: translatedTrail[translatedTrail.length - 1].label, path: '/admin', onClick: () => navigateSystemSubTab('settings') }, { label: pageTitle }]
      : translatedTrail;

  if (isLoading) {
    return <LariLoader variant="page" label={t('Loading admin console')} />;
  }

  return (
    <Flex vertical gap="large" className="admin-page-shell">
      {!host.registry && (
        <aside aria-label={t('Standalone test navigation')}>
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
        subtitle={t(adminPageDescription(tab, systemSubTab))}
        hideSubtitle={hideSubtitle || !mayOpenTab}
        primaryAction={mayOpenTab || redirectsToLanding
          ? undefined
          : <Button type="primary" onClick={() => (navigate ?? navigateStandalone)('/')}>{t('Back to home')}</Button>}
        status={usersLoaded && tab === 'users'
          ? <Tag>{tn(stats.activeUsers, '{count} active user', '{count} active users')}</Tag>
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
              <NoAccessReason />
            )
          ) : adminFailure || tabFailure ? (
            <LariErrorState
              variant="panel"
              error={(adminFailure ?? tabFailure)?.error}
              subject={pageTitle}
              retry={() => void (adminFailure ? loadAdmin() : loadTabData())}
            />
          ) : tab === 'settings' && canConfigure && (!settings || settingsTenantRef.current !== (profile?.tenantId ?? '')) ? (
            <LariPageSkeleton label={t('Loading system settings')} rows={6} card />
          ) : (
          <AdminPageContent
            tab={tab}
            systemSubTab={systemSubTab}
            settings={settings}
            users={users}
            agents={agents}
            agentsLoaded={agentsLoaded}
            budgetsLoaded={budgetsLoaded}
            usersLoaded={usersLoaded}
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
            onModulesChange={handleModulesChange}
            onNotice={showNotice}
            onError={setError}
            onHomeTabLabel={setHomeTabLabel}
            onNavigateSystemSubTab={navigateSystemSubTab}
            onNavigateTab={navigateTab}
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






