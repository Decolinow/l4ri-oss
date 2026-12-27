import React from 'react';
import { LariLoader } from '../../design-system/components/LariLoader';
import {
  hasPermission,
  TENANTS_MANAGE_PERMISSION,
} from '../../features/admin/accessControl';
import { canOpenAdminTab } from '../../features/admin/adminPermissions';
import type { FrontendGate, FrontendScreenProps, LariFrontendModule } from './frontendContracts';
import {
  adminRouteTitle,
  type AdminFrontendRouteId,
} from './adminFrontendRouteManifest';
import { msg, t } from '../../i18n';

/**
 * The menu entry of an Administration screen shows when the person holds the permission that opens it (see
 * `ADMIN_TAB_PERMISSIONS`). The role alone decides nothing: a custom access profile never carries the Administrator role.
 */
const opensTab = (tab: string, extra?: FrontendGate): FrontendGate => (context) =>
  canOpenAdminTab(tab, context.roles, context.permissions) && (extra?.(context) ?? true);

function AdminScreen({ navigate }: FrontendScreenProps) {
  return (
    <React.Suspense fallback={<LariLoader variant="page" label={t('Loading admin console')} />}>
      <LazyAdminPage onBack={() => navigate('/')} navigate={navigate} />
    </React.Suspense>
  );
}

const LazyAdminPage = React.lazy(() => import('../../pages/AdminPage/AdminPage'));
const LazyMcpOAuthCallbackPage = React.lazy(() => import('../../features/admin-integrations/McpOAuthCallbackPage'));

/** The return page of the OAuth sign-in of a remote MCP server; the authorization server redirects the administrator here. */
function McpOAuthCallbackScreen({ navigate }: FrontendScreenProps) {
  return (
    <React.Suspense fallback={<LariLoader variant="page" label={t('Finishing the connection')} />}>
      <LazyMcpOAuthCallbackPage navigate={navigate} />
    </React.Suspense>
  );
}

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
  label: msg('Administration'),
  // No module-level gate: each menu entry declares its own permission, and a direct visit to a screen the person may not
  // open shows the "You do not have access" state instead of a Not found page.
  navigationGroups: [
    {
      id: 'knowledge-ai',
      label: msg('Knowledge & AI'),
      order: 60,
    },
    {
      id: 'administration',
      label: msg('Administration'),
      order: 80,
      sections: [
        { id: 'system', label: msg('Platform setup'), order: 10 },
        { id: 'channels', label: msg('Channels'), order: 15 },
        { id: 'governance', label: msg('Governance'), order: 20 },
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
    // Its menu entry is hidden for who also sees what was spent: the route names the browser tab itself.
    { ...adminRoute('admin-budgets', '/admin/budgets'), title: adminRouteTitle('admin-budgets') },
    adminRoute('admin-pricing', '/admin/pricing'),
    adminRoute('admin-rag', '/admin/rag'),
    adminRoute('admin-integrations', '/admin/integrations'),
    adminRoute('admin-skills', '/admin/skills'),
    adminRoute('admin-prompts', '/admin/prompts'),
    adminRoute('admin-placeholders', '/admin/placeholders'),
    adminRoute('admin-secrets', '/admin/secrets'),
    adminRoute('admin-whatsapp', '/admin/whatsapp'),
    adminRoute('admin-telegram', '/admin/telegram'),
    adminRoute('admin-home', '/admin/home'),
    adminRoute('admin-voice', '/admin/voice'),
    adminRoute('admin-memory', '/admin/memory'),
    adminRoute('admin-storage', '/admin/storage'),
    adminRoute('admin-analytics', '/admin/analytics'),
    adminRoute('admin-security-audit', '/admin/security-audit'),
    { id: 'admin-oauth-mcp-callback', path: '/oauth/mcp/callback', screen: McpOAuthCallbackScreen, navigationRouteId: 'admin-integrations' },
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
      // One "Spend" entry: this one is only for who may set limits and not see what was spent.
      visibleWhen: (context) => opensTab('budgets')(context) && !opensTab('analytics')(context),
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
      id: 'admin-whatsapp-nav',
      label: adminRouteTitle('admin-whatsapp'),
      group: 'administration',
      section: 'channels',
      routeId: 'admin-whatsapp',
      order: 38,
      icon: 'whatsapp',
      visibleWhen: opensTab('whatsapp'),
    },
    {
      id: 'admin-telegram-nav',
      label: adminRouteTitle('admin-telegram'),
      group: 'administration',
      section: 'channels',
      routeId: 'admin-telegram',
      order: 39,
      icon: 'telegram',
      visibleWhen: opensTab('telegram'),
    },
    {
      id: 'admin-home-nav',
      label: adminRouteTitle('admin-home'),
      group: 'administration',
      routeId: 'admin-home',
      order: 75,
      icon: 'home',
      visibleWhen: opensTab('home'),
    },
    {
      id: 'admin-voice-nav',
      label: adminRouteTitle('admin-voice'),
      group: 'administration',
      section: 'system',
      routeId: 'admin-voice',
      order: 95,
      icon: 'audio',
      visibleWhen: opensTab('voice'),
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
      order: 30,
      icon: 'currency',
      visibleWhen: opensTab('analytics'),
    },
  ],
};
