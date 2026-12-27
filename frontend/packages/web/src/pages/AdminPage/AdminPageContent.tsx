import React, { lazy, Suspense, useMemo } from 'react';
import { PERMISSIONS } from '../../features/admin/adminPermissions';
import { useCanUse } from '../../features/admin/useCanUse';
import type {
  AdminAgent,
  AdminBudget,
  AdminTool,
  ModuleStatus,
  RagCollection,
  SystemSettings,
  UserAccessProfile,
} from '../../types';
import type { AdminTab, AgentsView, PricingView, SystemStatusView, SystemSubTab, TenantsView } from './adminNavigation';
import { Button, Flex } from 'antd';
import { LariTabs } from '../../design-system/components/LariTabs';
import { lariIcons } from '../../design-system/icons/lariIcons';
import { SpendTabs } from '../../features/spend/SpendTabs';
import { LariPageSkeleton } from '../../design-system/components/LariPageSkeleton';
import { ScreenLoadBoundary } from '../../app/frontend/lazyScreen';
import { msg, t } from '../../i18n';

// One file per panel: opening a tab downloads that tab only.
const RagAdminSection = lazy(() => import('../../features/admin-rag/RagAdminSection'));
const IntegrationsAdminPanel = lazy(() => import('../../features/admin-integrations/IntegrationsAdminPanel'));
const PlaceholdersAdminPanel = lazy(() => import('../../features/admin-placeholders/PlaceholdersAdminPanel'));
const SkillsAdminPanel = lazy(() => import('../../features/admin-skills/SkillsAdminPanel'));
const PromptsAdminPanel = lazy(() => import('../../features/admin-prompts/PromptsAdminPanel'));
const SecretsAdminPanel = lazy(() => import('../../features/admin-secrets/SecretsAdminPanel'));
const WhatsAppAdminPanel = lazy(() => import('../../features/admin-whatsapp/WhatsAppAdminPanel'));
const TelegramAdminPanel = lazy(() => import('../../features/admin-telegram/TelegramAdminPanel'));
const HomeAdminPanel = lazy(() => import('../../features/home/HomeAdminPanel'));
const VoiceAdminPanel = lazy(() => import('../../features/admin-voice/VoiceAdminPanel'));
const MemoryAdminSection = lazy(() => import('../../features/admin-memory-policy/MemoryAdminSection'));
const StoragePreferencesPanel = lazy(() => import('../../features/admin-storage/StoragePreferencesPanel'));
const UsageAnalyticsAdminPanel = lazy(() => import('../../features/admin-usage-analytics/UsageAnalyticsAdminPanel'));
const SecurityAuditAdminPanel = lazy(() => import('../../features/admin-security-audit/SecurityAuditAdminPanel'));
const TenantsTab = lazy(() => import('../../features/admin-tenants/TenantsTab').then((module) => ({ default: module.TenantsTab })));
const SystemStatusPanel = lazy(() => import('../../features/admin-status/SystemStatusPanel'));
const SettingsTab = lazy(() => import('../../features/admin-settings/SettingsTab').then((module) => ({ default: module.SettingsTab })));
const RegionalSettingsCard = lazy(() => import('../../features/admin-settings/RegionalSettingsCard').then((module) => ({ default: module.RegionalSettingsCard })));
const ImageInputSettingsCard = lazy(() => import('../../features/admin-settings/ImageInputSettingsCard').then((module) => ({ default: module.ImageInputSettingsCard })));
const PlanLimitsCard = lazy(() => import('../../features/admin-settings/PlanLimitsCard').then((module) => ({ default: module.PlanLimitsCard })));
const ContextSettingsTab = lazy(() => import('../../features/admin-context/ContextSettingsTab'));
const UsersTab = lazy(() => import('../../features/admin-users/UsersTab').then((module) => ({ default: module.UsersTab })));
const AccessProfilesPanel = lazy(() => import('../../features/admin-access-profiles/AccessProfilesPanel'));
const AgentsTab = lazy(() => import('../../features/admin-agents/AgentsTab').then((module) => ({ default: module.AgentsTab })));
const BudgetsTab = lazy(() => import('../../features/admin-budgets/BudgetsTab').then((module) => ({ default: module.BudgetsTab })));
const BudgetProgressPanel = lazy(() => import('../../features/admin-budgets/BudgetProgressPanel'));
const PricingPanel = lazy(() => import('../../features/admin-pricing/PricingPanel'));

export interface AdminPageContentProps {
  tab: AdminTab;
  systemSubTab: SystemSubTab;
  settings: SystemSettings | null;
  users: UserAccessProfile[];
  agents: AdminAgent[];
  tools: AdminTool[];
  budgets: AdminBudget[];
  budgetProgressRefreshKey: number;
  ragCollections: RagCollection[];
  modules: ModuleStatus[];
  currentUserId?: string;
  canManageTenants: boolean;
  onSettingsChange: (settings: SystemSettings) => void;
  onUsersChange: (users: UserAccessProfile[]) => void;
  onAgentsChange: (agents: AdminAgent[]) => void;
  onToolsChange: (tools: AdminTool[]) => void;
  onBudgetsChange: (budgets: AdminBudget[]) => void;
  onModulesChange: (modules: ModuleStatus[]) => void;
  onNotice: (message: string) => void;
  onHomeTabLabel?: (label: string) => void;
  onError: (message: string | null) => void;
  onNavigateSystemSubTab: (subTab: SystemSubTab) => void;
  /** Opens another admin tab (the Status warning that no budget exists opens Budgets). */
  onNavigateTab?: (tab: AdminTab) => void;
  /** The open view of the Pricing screen and the way to change it (kept in the address as `?view=`). */
  pricingView?: PricingView;
  onNavigatePricingView?: (view: PricingView) => void;
  /** The open views of the Agents and Tenants screens (kept in the address as `?view=`). */
  systemStatusView?: SystemStatusView;
  systemStatusCategory?: string;
  onNavigateSystemStatusView?: (view: SystemStatusView, category?: string) => void;
  agentsView?: AgentsView;
  onNavigateAgentsView?: (view: AgentsView) => void;
  tenantsView?: TenantsView;
  /** The tenant the Access view is filtered on (`?tenant=`). */
  tenantsAccessTenant?: string;
  onNavigateTenantsView?: (view: TenantsView, tenantId?: string) => void;
  /** Changes when the RAG section has to read a new address (a click on the RAG menu entry); remounts it. */
  ragResetKey?: number;
  /** False until the first answer for the list arrives; the screen shows placeholder rows meanwhile. */
  usersLoaded?: boolean;
  agentsLoaded?: boolean;
  budgetsLoaded?: boolean;
  /** The host's router, when the console is embedded; without it the RAG section writes the address itself. */
  onNavigateRagPath?: (path: string) => void;
  /** The router, for the links of the access profile "Used by" panel. */
  onNavigate?: (path: string) => void;
}

/** The screens about cost, and what each one is about, so each links to the others. */
const COST_SCREENS = [
  { tab: 'analytics', label: msg('See what was spent') },
  { tab: 'budgets', label: msg('Set spending limits') },
  { tab: 'pricing', label: msg('See model prices') },
] as const;

export function AdminPageContent({
  tab,
  systemSubTab,
  settings,
  users,
  agents,
  tools,
  budgets,
  budgetProgressRefreshKey,
  ragCollections,
  modules,
  currentUserId,
  canManageTenants,
  onSettingsChange,
  onUsersChange,
  onAgentsChange,
  onToolsChange,
  onBudgetsChange,
  onModulesChange,
  onNotice,
  onError,
  onHomeTabLabel,
  onNavigateSystemSubTab,
  onNavigateTab,
  pricingView,
  onNavigatePricingView,
  systemStatusView,
  systemStatusCategory,
  onNavigateSystemStatusView,
  agentsView,
  onNavigateAgentsView,
  tenantsView,
  tenantsAccessTenant,
  onNavigateTenantsView,
  ragResetKey,
  usersLoaded = true,
  agentsLoaded = true,
  budgetsLoaded = true,
  onNavigateRagPath,
  onNavigate,
}: AdminPageContentProps) {
  const can = useCanUse();
  // Status needs the status permission; the other System views need the configure permission.
  const canConfigure = can(PERMISSIONS.systemConfigure);
  const canViewStatus = can(PERMISSIONS.statusView) || canConfigure;
  const canManageBilling = can(PERMISSIONS.billingManage);
  const canSetPlanLimits = can(PERMISSIONS.plansSettings);
  // A link to a screen the person may not open is not offered.
  const costScreens = COST_SCREENS.filter((screen) => screen.tab !== tab
    // What was spent and the limits are tabs of one page; only the prices stay a link.
    && (tab === 'pricing' || screen.tab === 'pricing')
    && can(screen.tab === 'analytics' ? PERMISSIONS.usageRead : PERMISSIONS.billingManage));
  const systemTabs = [
    // One glyph per concept (the icon registry): the gear is Settings only, Status is the dashboard glyph.
    ...(canConfigure ? [
      { id: 'settings', label: t('Settings'), icon: <lariIcons.settings aria-hidden /> },
      { id: 'regional', label: t('Regional'), icon: <lariIcons.regional aria-hidden /> },
      { id: 'context', label: t('Context'), icon: <lariIcons.context aria-hidden /> },
      { id: 'images', label: t('Images'), icon: <lariIcons.image aria-hidden /> },
    ] : []),
    ...(canSetPlanLimits ? [{ id: 'plans', label: t('Plans'), icon: <lariIcons.parameters aria-hidden /> }] : []),
    ...(canViewStatus ? [{ id: 'status', label: t('Status'), icon: <lariIcons.status aria-hidden /> }] : []),
  ];
  const enabledModuleCategories = useMemo(
    () => new Set(modules.filter((module) => module.isEnabled).map((module) => module.category)),
    [modules]
  );
  // Without lari.system.configure the module list is not readable: a screen is not hidden on a category the page cannot know.
  const categoryOn = (category: string) => !canConfigure || enabledModuleCategories.has(category as never);

  return (
    <Flex vertical gap="large" className="admin-page-content">
      {onNavigate && (tab === 'analytics' || tab === 'budgets' || tab === 'pricing') && <SpendTabs active={tab} onNavigate={onNavigate} />}
      {onNavigateTab && COST_SCREENS.some((screen) => screen.tab === tab) && costScreens.length > 0 && (
        <nav aria-label={t('Related cost screens')}>
          <Flex gap="middle" wrap>
            {costScreens.map((screen) => (
              <Button key={screen.tab} type="link" className="lari-u-padding-0" onClick={() => onNavigateTab(screen.tab)}>{t(screen.label)}</Button>
            ))}
          </Flex>
        </nav>
      )}
      {/* Keyed by tab, so a panel that could not be downloaded does not keep the next one from showing. */}
      <ScreenLoadBoundary key={tab}>
      <Suspense fallback={<LariPageSkeleton label={t('Loading')} />}>
      {tab === 'settings' && (settings || !canConfigure) && (
        <Flex vertical gap="middle">
          {/* A person who only has Status gets no second row of one tab above the views of Status. */}
          {systemTabs.length > 1 && (
            <LariTabs
              ariaLabel={t('System sections')}
              activeId={systemSubTab}
              onChange={(id) => onNavigateSystemSubTab(id as SystemSubTab)}
              tabs={systemTabs}
            />
          )}
          {systemSubTab === 'settings' && settings && canConfigure ? (
            <SettingsTab
              settings={settings}
              agents={agents}
              onSettingsChange={onSettingsChange}
              onNotice={onNotice}
              onError={onError}
            />
          ) : systemSubTab === 'regional' && settings && canConfigure ? (
            // The regional card saves on its own; the saved values also update the copy of the settings that
            // "Save registration settings" sends back, so that save never overwrites them with stale ones.
            <RegionalSettingsCard
              onNotice={onNotice}
              onError={onError}
              onSaved={(presentation) => onSettingsChange({ ...settings, presentation })}
            />
          ) : systemSubTab === 'context' && canConfigure ? (
            <ContextSettingsTab onNotice={onNotice} onError={onError} />
          ) : systemSubTab === 'images' && canConfigure ? (
            <ImageInputSettingsCard modules={modules} onNotice={onNotice} onError={onError} />
          ) : systemSubTab === 'plans' && canSetPlanLimits ? (
            <PlanLimitsCard onNotice={onNotice} onError={onError} />
          ) : (
            <SystemStatusPanel
              agents={agents}
              budgets={budgets}
              modules={modules}
              ragCollections={ragCollections}
              users={users}
              view={systemStatusView}
              moduleCategory={systemStatusCategory}
              onViewChange={onNavigateSystemStatusView}
              onModulesChange={onModulesChange}
              onError={onError}
              canConfigure={canConfigure}
              onOpenBudgets={onNavigateTab && canManageBilling ? () => onNavigateTab('budgets') : undefined}
              onOpenPricing={onNavigateTab && canManageBilling ? () => onNavigateTab('pricing') : undefined}
            />
          )}
        </Flex>
      )}

      {tab === 'users' && (
        <UsersTab
          listLoading={!usersLoaded}
          users={users}
          onUsersChange={onUsersChange}
          currentUserId={currentUserId}
          onNotice={onNotice}
          onError={onError}
        />
      )}

      {tab === 'access-profiles' && (
        <AccessProfilesPanel onNotice={onNotice} onError={onError} onNavigate={onNavigate} />
      )}

      {tab === 'tenants' && canManageTenants && (
        <TenantsTab
          view={tenantsView}
          accessTenantId={tenantsAccessTenant}
          onViewChange={onNavigateTenantsView}
          onNotice={onNotice}
          onError={onError}
        />
      )}

      {tab === 'agents' && (
        <AgentsTab
          listLoading={!agentsLoaded}
          view={agentsView}
          onViewChange={onNavigateAgentsView}
          agents={agents}
          onAgentsChange={onAgentsChange}
          users={users}
          tools={tools}
          onToolsChange={onToolsChange}
          modules={modules}
          ragCollections={ragCollections}
          onNotice={onNotice}
          onError={onError}
        />
      )}

      {tab === 'budgets' && (
        <>
          <BudgetsTab
            listLoading={!budgetsLoaded}
            budgets={budgets}
            onBudgetsChange={onBudgetsChange}
            users={users}
            agents={agents}
            onNotice={onNotice}
            onError={onError}
          />
          {/* With no budget the table already carries the one "No limit for agent runs" warning, so there is no second empty panel. */}
          {budgets.length > 0 && (
            <BudgetProgressPanel
              agents={agents}
              users={users}
              refreshSignal={budgetProgressRefreshKey}
              onError={onError}
            />
          )}
        </>
      )}
      {tab === 'pricing' && (
        <PricingPanel
          modules={modules}
          canEdit={canManageTenants}
          view={pricingView}
          onViewChange={onNavigatePricingView}
          onNotice={onNotice}
          onError={onError}
        />
      )}
      {tab === 'rag' && categoryOn('VectorStorage') && (
        <RagAdminSection
          key={ragResetKey ?? 0}
          modules={modules}
          graphEnabled={categoryOn('GraphStorage')}
          onNotice={onNotice}
          onError={onError}
          onNavigatePath={onNavigateRagPath}
        />
      )}
      {tab === 'integrations' && (
        <IntegrationsAdminPanel onNotice={onNotice} onError={onError} />
      )}
      {tab === 'skills' && (
        <SkillsAdminPanel onNotice={onNotice} onError={onError} />
      )}
      {tab === 'prompts' && categoryOn('Prompts') && (
        <PromptsAdminPanel onNotice={onNotice} onError={onError} />
      )}
      {tab === 'placeholders' && (
        <PlaceholdersAdminPanel onNotice={onNotice} onError={onError} />
      )}
      {tab === 'secrets' && (
        <SecretsAdminPanel onNotice={onNotice} onError={onError} />
      )}
      {tab === 'whatsapp' && (
        <WhatsAppAdminPanel onNotice={onNotice} onError={onError} onNavigate={onNavigate} />
      )}
      {tab === 'home' && <HomeAdminPanel onNotice={onNotice} onError={onError} onTabLabel={onHomeTabLabel} />}
      {tab === 'voice' && <VoiceAdminPanel modules={modules} onNotice={onNotice} onError={onError} />}

      {tab === 'telegram' && (
        <TelegramAdminPanel modules={modules} onNotice={onNotice} onError={onError} />
      )}
      {tab === 'memory' && (
        <MemoryAdminSection modules={modules} onNotice={onNotice} onError={onError} />
      )}
      {tab === 'storage' && (
        <StoragePreferencesPanel modules={modules} onNotice={onNotice} onError={onError} />
      )}
      {tab === 'analytics' && (
        <UsageAnalyticsAdminPanel
          onOpenPricing={onNavigateTab ? () => onNavigateTab('pricing') : undefined}
          onOpenRun={onNavigate ? (runId) => onNavigate(`/runs/${encodeURIComponent(runId)}`) : undefined}
          onError={onError}
        />
      )}
      {tab === 'security-audit' && (
        <SecurityAuditAdminPanel onError={onError} />
      )}
      </Suspense>
      </ScreenLoadBoundary>
    </Flex>
  );
}




