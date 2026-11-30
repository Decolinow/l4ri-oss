import React from 'react';
import { LariLoader } from '../../design-system/components/LariLoader';
import {
  hasPermission,
  RUNS_READ_ALL_PERMISSION,
  TENANTS_MANAGE_PERMISSION,
} from '../../features/admin/accessControl';
import { canOpenAdminTab } from '../../features/admin/adminPermissions';
import type { FrontendGate, FrontendScreenProps, LariFrontendModule } from './frontendContracts';
import {
  adminRouteTitle,
  type AdminFrontendRouteId,
} from './adminFrontendRouteManifest';

/**
 * The menu entry of an Administration screen shows when the person holds the permission that opens it (see
 * `ADMIN_TAB_PERMISSIONS`). The role alone decides nothing: a custom access profile never carries the Administrator role.
 */
const opensTab = (tab: string, extra?: FrontendGate): FrontendGate => (context) =>
  canOpenAdminTab(tab, context.roles, context.permissions) && (extra?.(context) ?? true);

function AdminScreen({ navigate }: FrontendScreenProps) {
  return (
    <React.Suspense fallback={<LariLoader variant="page" label="Loading admin console" />}>
      <LazyAdminPage onBack={() => navigate('/')} navigate={navigate} />
    </React.Suspense>
  );
}

const LazyAdminPage = React.lazy(() => import('../../pages/AdminPage/AdminPage'));
const LazyRunHistoryPage = React.lazy(() => import('../../features/trace/RunHistoryPage'));
const LazyMcpOAuthCallbackPage = React.lazy(() => import('../../features/admin-integrations/McpOAuthCallbackPage'));

/** The return page of the OAuth sign-in of a remote MCP server; the authorization server redirects the administrator here. */
function McpOAuthCallbackScreen({ navigate }: FrontendScreenProps) {
  return (
    <React.Suspense fallback={<LariLoader variant="page" label="Finishing the connection" />}>
      <LazyMcpOAuthCallbackPage navigate={navigate} />
    </React.Suspense>
  );
}

function AdminRunsScreen({ navigate }: FrontendScreenProps) {
  return (
    <React.Suspense fallback={<LariLoader variant="page" label="Loading runs" />}>
      <LazyRunHistoryPage
        scope="all"
        onOpenRun={(runId) => navigate(`/runs/${encodeURIComponent(runId)}`)}
        onOpenSession={(sessionId) => navigate(`/chat/${encodeURIComponent(sessionId)}`)}
      />
    </React.Suspense>
  );
}

/**
 * The all-users run history needs the permission itself (the API refuses an Administrator without it), so, like the
 * tenant screens, the Administrator role alone is not enough.
 */
const canReadAllRuns: FrontendGate = (context) => hasPermission([...context.permissions], RUNS_READ_ALL_PERMISSION);

/**
 * Tenant management is offered to the profiles that hold the tenant-management permission itself, exactly
 * as the Tenants tab of System was: unlike the module permissions, the Administrator role alone is not enough.
 */
const canManageTenants: FrontendGate = (context) => hasPermission([...context.permissions], TENANTS_MANAGE_PERMISSION);

const adminRoute = (id: AdminFrontendRouteId, path: string, visibleWhen?: FrontendGate) => ({
  id,
  path,
  screen: AdminScreen,
  ...(visibleWhen ? { visibleWhen } : {}),
});

export const adminFrontendModule: LariFrontendModule = {
  id: 'administration',
  version: '1.0.0',
  label: 'Administration',
  // No module-level gate: each menu entry declares its own permission, and a direct visit to a screen the person may not
  // open shows the "You do not have access" state instead of a Not found page.
  navigationGroups: [
    {
      id: 'knowledge-ai',
      label: 'Knowledge & AI',
      order: 60,
    },
    {
      id: 'administration',
      label: 'Administration',
      order: 80,
      sections: [
        { id: 'system', label: 'Platform setup', order: 10 },
        { id: 'governance', label: 'Governance', order: 20 },
      ],
    },
  ],
  routes: [
    adminRoute('admin-settings', '/admin'),
    adminRoute('admin-users', '/admin/users'),
    adminRoute('admin-access-profiles', '/admin/access-profiles'),
    // Not gated here, like the flag-gated screens: the shell opens the admin page, which sends a user without the permission
    // to System with a notice. A gated route would end in a Not found screen. The menu entry below is still hidden without it.
    adminRoute('admin-tenants', '/admin/tenants'),
    adminRoute('admin-agents', '/admin/agents'),
    adminRoute('admin-budgets', '/admin/budgets'),
    adminRoute('admin-pricing', '/admin/pricing'),
    adminRoute('admin-rag', '/admin/rag'),
    adminRoute('admin-integrations', '/admin/integrations'),
    adminRoute('admin-skills', '/admin/skills'),
    adminRoute('admin-prompts', '/admin/prompts'),
    adminRoute('admin-placeholders', '/admin/placeholders'),
    adminRoute('admin-secrets', '/admin/secrets'),
    adminRoute('admin-memory', '/admin/memory'),
    adminRoute('admin-storage', '/admin/storage'),
    adminRoute('admin-analytics', '/admin/analytics'),
    adminRoute('admin-security-audit', '/admin/security-audit'),
    { id: 'admin-oauth-mcp-callback', path: '/oauth/mcp/callback', screen: McpOAuthCallbackScreen, navigationRouteId: 'admin-integrations' },
    { id: 'admin-runs', path: '/admin/runs', screen: AdminRunsScreen, visibleWhen: canReadAllRuns },
  ],
  navigation: [
    {
      id: 'admin-settings-nav',
      label: adminRouteTitle('admin-settings'),
      group: 'administration',
      section: 'system',
      routeId: 'admin-settings',
      order: 10,
      icon: 'settings',
      visibleWhen: opensTab('settings'),
    },
    {
      id: 'admin-tenants-nav',
      label: adminRouteTitle('admin-tenants'),
      group: 'administration',
      section: 'system',
      routeId: 'admin-tenants',
      order: 15,
      // The hierarchy glyph ('building') belongs to the agent tree; an organisation is the bank glyph.
      icon: 'bank',
      visibleWhen: canManageTenants,
    },
    {
      id: 'admin-users-nav',
      label: adminRouteTitle('admin-users'),
      group: 'administration',
      routeId: 'admin-users',
      order: 20,
      icon: 'team',
      visibleWhen: opensTab('users'),
    },
    {
      id: 'admin-access-profiles-nav',
      label: adminRouteTitle('admin-access-profiles'),
      group: 'administration',
      section: 'governance',
      routeId: 'admin-access-profiles',
      order: 25,
      icon: 'lock',
      visibleWhen: opensTab('access-profiles'),
    },
    {
      id: 'admin-budgets-nav',
      label: adminRouteTitle('admin-budgets'),
      group: 'administration',
      section: 'governance',
      routeId: 'admin-budgets',
      order: 30,
      icon: 'currency',
      visibleWhen: opensTab('budgets'),
    },
    {
      id: 'admin-secrets-nav',
      label: adminRouteTitle('admin-secrets'),
      group: 'administration',
      section: 'system',
      routeId: 'admin-secrets',
      order: 35,
      icon: 'key',
      visibleWhen: opensTab('secrets'),
    },
    {
      id: 'admin-security-audit-nav',
      label: adminRouteTitle('admin-security-audit'),
      group: 'administration',
      section: 'governance',
      routeId: 'admin-security-audit',
      order: 40,
      icon: 'safety',
      visibleWhen: opensTab('security-audit'),
    },
    {
      id: 'admin-runs-nav',
      label: 'Runs',
      group: 'administration',
      section: 'governance',
      routeId: 'admin-runs',
      order: 45,
      icon: 'send',
      visibleWhen: canReadAllRuns,
    },
    {
      id: 'admin-agents-nav',
      label: adminRouteTitle('admin-agents'),
      group: 'knowledge-ai',
      routeId: 'admin-agents',
      order: 10,
      icon: 'agent',
      visibleWhen: opensTab('agents'),
    },
    {
      id: 'admin-pricing-nav',
      label: adminRouteTitle('admin-pricing'),
      group: 'administration',
      section: 'system',
      routeId: 'admin-pricing',
      order: 37,
      icon: 'tags',
      visibleWhen: opensTab('pricing'),
    },
    {
      id: 'admin-rag-nav',
      label: adminRouteTitle('admin-rag'),
      group: 'knowledge-ai',
      routeId: 'admin-rag',
      order: 30,
      icon: 'database',
      visibleWhen: opensTab('rag', (context) => context.featureFlags?.['admin.category.VectorStorage'] === true),
    },
    {
      id: 'admin-memory-nav',
      label: adminRouteTitle('admin-memory'),
      group: 'knowledge-ai',
      routeId: 'admin-memory',
      order: 40,
      icon: 'bulb',
      visibleWhen: opensTab('memory'),
    },
    {
      id: 'admin-skills-nav',
      label: adminRouteTitle('admin-skills'),
      group: 'knowledge-ai',
      routeId: 'admin-skills',
      order: 50,
      icon: 'experiment',
      visibleWhen: opensTab('skills'),
    },
    {
      id: 'admin-prompts-nav',
      label: adminRouteTitle('admin-prompts'),
      group: 'knowledge-ai',
      routeId: 'admin-prompts',
      order: 55,
      icon: 'message',
      visibleWhen: opensTab('prompts', (context) => context.featureFlags?.['admin.category.Prompts'] === true),
    },
    {
      id: 'admin-integrations-nav',
      label: adminRouteTitle('admin-integrations'),
      group: 'administration',
      routeId: 'admin-integrations',
      order: 70,
      icon: 'api',
      visibleWhen: opensTab('integrations'),
    },
    {
      id: 'admin-placeholders-nav',
      label: adminRouteTitle('admin-placeholders'),
      group: 'administration',
      section: 'system',
      routeId: 'admin-placeholders',
      order: 80,
      icon: 'app',
      visibleWhen: opensTab('placeholders'),
    },
    {
      id: 'admin-storage-nav',
      label: adminRouteTitle('admin-storage'),
      group: 'administration',
      section: 'system',
      routeId: 'admin-storage',
      order: 90,
      icon: 'cloud',
      visibleWhen: opensTab('storage', (context) => context.featureFlags?.['admin.category.Storage'] === true),
    },
    {
      id: 'admin-analytics-nav',
      label: adminRouteTitle('admin-analytics'),
      group: 'administration',
      routeId: 'admin-analytics',
      order: 100,
      icon: 'chart',
      visibleWhen: opensTab('analytics'),
    },
  ],
};
