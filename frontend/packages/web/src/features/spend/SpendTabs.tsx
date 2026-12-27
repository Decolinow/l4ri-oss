import { useFrontendHost } from '../../app/frontend/frontendHostContext';
import { LariTabs } from '../../design-system/components/LariTabs';
import { t } from '../../i18n';
import { canOpenAdminTab } from '../admin/adminPermissions';

/**
 * The tabs of the company's one Spend page: what was spent, the limits, the model prices, and what installed modules add (spend by brand).
 * Each tab keeps its own address, and only those the person may open are offered.
 */
export function SpendTabs({ active, onNavigate }: { active: string; onNavigate: (path: string) => void }) {
  const { context, registry } = useFrontendHost();
  const tabs = [
    ...(canOpenAdminTab('analytics', context.roles, context.permissions) ? [{ id: 'analytics', label: t('Spent'), path: '/admin/analytics' }] : []),
    ...(canOpenAdminTab('budgets', context.roles, context.permissions) ? [{ id: 'budgets', label: t('Limits'), path: '/admin/budgets' }] : []),
    ...(canOpenAdminTab('pricing', context.roles, context.permissions) ? [{ id: 'pricing', label: t('Model prices'), path: '/admin/pricing' }] : []),
    ...(registry?.getSpendTabs(context) ?? []).map((tab) => ({ id: tab.id, label: t(tab.label), path: tab.path })),
  ];
  if (tabs.length < 2) return null;
  return (
    <LariTabs
      ariaLabel={t('Spend sections')}
      activeId={active}
      onChange={(id) => { const target = tabs.find((tab) => tab.id === id); if (target) onNavigate(target.path); }}
      tabs={tabs.map(({ id, label }) => ({ id, label }))}
    />
  );
}
