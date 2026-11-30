import React, { useMemo } from 'react';
import RagAdminSection from '../../features/admin-rag/RagAdminSection';
import IntegrationsAdminPanel from '../../features/admin-integrations/IntegrationsAdminPanel';
import PlaceholdersAdminPanel from '../../features/admin-placeholders/PlaceholdersAdminPanel';
import SkillsAdminPanel from '../../features/admin-skills/SkillsAdminPanel';
import PromptsAdminPanel from '../../features/admin-prompts/PromptsAdminPanel';
import SecretsAdminPanel from '../../features/admin-secrets/SecretsAdminPanel';
import MemoryAdminSection from '../../features/admin-memory-policy/MemoryAdminSection';
import StoragePreferencesPanel from '../../features/admin-storage/StoragePreferencesPanel';
import UsageAnalyticsAdminPanel from '../../features/admin-usage-analytics/UsageAnalyticsAdminPanel';
import SecurityAuditAdminPanel from '../../features/admin-security-audit/SecurityAuditAdminPanel';
import { TenantsTab } from '../../features/admin-tenants/TenantsTab';
import SystemStatusPanel from '../../features/admin-status/SystemStatusPanel';
import { SettingsTab } from '../../features/admin-settings/SettingsTab';
import { RegionalSettingsCard } from '../../features/admin-settings/RegionalSettingsCard';
import ContextSettingsTab from '../../features/admin-context/ContextSettingsTab';
import { UsersTab } from '../../features/admin-users/UsersTab';
import AccessProfilesPanel from '../../features/admin-access-profiles/AccessProfilesPanel';
import { PERMISSIONS } from '../../features/admin/adminPermissions';
import { useCanUse } from '../../features/admin/useCanUse';
import { AgentsTab } from '../../features/admin-agents/AgentsTab';
import { BudgetsTab } from '../../features/admin-budgets/BudgetsTab';
import BudgetProgressPanel from '../../features/admin-budgets/BudgetProgressPanel';
import PricingPanel from '../../features/admin-pricing/PricingPanel';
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
import { Flex } from 'antd';
import { LariTabs } from '../../design-system/components/LariTabs';
import { lariIcons } from '../../design-system/icons/lariIcons';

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
  onError: (message: string | null) => void;
  onNavigateSystemSubTab: (subTab: SystemSubTab) => void;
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
  /** The host's router, when the console is embedded; without it the RAG section writes the address itself. */
  onNavigateRagPath?: (path: string) => void;
  /** The router, for the links of the access profile "Used by" panel. */
  onNavigate?: (path: string) => void;
}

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
  onNavigateSystemSubTab,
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
  onNavigateRagPath,
  onNavigate,
}: AdminPageContentProps) {
  const can = useCanUse();
  // Status needs the status permission; the other System views need the configure permission.
  const canConfigure = can(PERMISSIONS.systemConfigure);
  const canViewStatus = can(PERMISSIONS.statusView) || canConfigure;
  const systemTabs = [
    // One glyph per concept (the icon registry): the gear is Settings only, Status is the dashboard glyph.
    ...(canConfigure ? [
      { id: 'settings', label: 'Settings', icon: <lariIcons.settings /> },
      { id: 'regional', label: 'Regional', icon: <lariIcons.regional /> },
      { id: 'context', label: 'Context', icon: <lariIcons.context /> },
    ] : []),
    ...(canViewStatus ? [{ id: 'status', label: 'Status', icon: <lariIcons.status /> }] : []),
  ];
  const enabledModuleCategories = useMemo(
    () => new Set(modules.filter((module) => module.isEnabled).map((module) => module.category)),
    [modules]
  );
  // Without lari.system.configure the module list is not readable: a screen is not hidden on a category the page cannot know.
  const categoryOn = (category: string) => !canConfigure || enabledModuleCategories.has(category as never);

  return (
    <Flex vertical gap="large" className="admin-page-content">
      {tab === 'settings' && (settings || !canConfigure) && (
        <Flex vertical gap="middle">
          <LariTabs
            ariaLabel="System sections"
            activeId={systemSubTab}
            onChange={(id) => onNavigateSystemSubTab(id as SystemSubTab)}
            tabs={systemTabs}
          />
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
            />
          )}
        </Flex>
      )}

      {tab === 'users' && (
        <UsersTab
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
            budgets={budgets}
            onBudgetsChange={onBudgetsChange}
            users={users}
            agents={agents}
            onNotice={onNotice}
            onError={onError}
          />
          <BudgetProgressPanel
            agents={agents}
            users={users}
            refreshSignal={budgetProgressRefreshKey}
            onError={onError}
          />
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
      {tab === 'memory' && (
        <MemoryAdminSection modules={modules} onNotice={onNotice} onError={onError} />
      )}
      {tab === 'storage' && (
        <StoragePreferencesPanel modules={modules} onNotice={onNotice} onError={onError} />
      )}
      {tab === 'analytics' && (
        <UsageAnalyticsAdminPanel onError={onError} />
      )}
      {tab === 'security-audit' && (
        <SecurityAuditAdminPanel onError={onError} />
      )}
    </Flex>
  );
}




