import React, { useCallback, useState } from 'react';
import { LariTabs } from '../../design-system/components/LariTabs';
import type { AdminAgent, AdminBudget, ModuleStatus, RagCollection, UserAccessProfile } from '../../types';
import ModulesPanel from './ModulesPanel';
import StatusOverview, { useSystemStatusData } from './StatusOverview';
import { SupportReportButton } from './SupportReportButton';
import StorageHealthPanel from './StorageHealthPanel';

/** The tabs of System status; the address keeps the choice as `?view=`. */
export type SystemStatusViewId = 'status' | 'services' | 'operations' | 'storage' | 'modules';

const REPORT_VIEWS: readonly SystemStatusViewId[] = ['status', 'services', 'operations'];

/**
 * System, Status, one short screen per tab so nothing needs a long scroll. Status (opens first): "Needs attention", the counts of the
 * install and the dependency health table. Services: persistence, stores, model providers, telemetry, storage provider and remote MCP.
 * Operations: budgets, approvals, backup, retention, limits and build. Those three share one load of the status report. Storage and
 * health: what each service holds, one service at a time (loaded when it opens, never polled). Modules: the module list with its
 * enable switches, parameter dialogs and filter. The support report button belongs to all of them and sits in the tab bar.
 */
export default function SystemStatusPanel({
  agents,
  budgets,
  modules,
  ragCollections,
  users,
  onModulesChange,
  onError,
  view: controlledView,
  onViewChange,
  moduleCategory,
}: {
  agents: AdminAgent[];
  budgets: AdminBudget[];
  modules: ModuleStatus[];
  ragCollections: RagCollection[];
  users: UserAccessProfile[];
  onModulesChange: (modules: ModuleStatus[]) => void;
  onError: (message: string | null) => void;
  /** The open tab (address `?view=`); when omitted the panel keeps it itself, starting on Status. */
  view?: SystemStatusViewId;
  onViewChange?: (view: SystemStatusViewId, category?: string) => void;
  /** The module category the Modules tab is filtered on (address `?category=`). */
  moduleCategory?: string;
}) {
  const [ownView, setOwnView] = useState<SystemStatusViewId>('status');
  const [ownCategory, setOwnCategory] = useState('');
  const view = controlledView ?? ownView;
  const category = moduleCategory ?? ownCategory;

  const changeView = useCallback((next: SystemStatusViewId, nextCategory?: string) => {
    setOwnView(next);
    setOwnCategory(nextCategory ?? '');
    onViewChange?.(next, nextCategory);
  }, [onViewChange]);

  const statusData = useSystemStatusData(REPORT_VIEWS.includes(view));
  const overview = (section: 'status' | 'services' | 'operations') => (
    <StatusOverview
      section={section}
      data={statusData}
      agents={agents}
      budgets={budgets}
      ragCollections={ragCollections}
      users={users}
      onOpenModules={(nextCategory) => changeView('modules', nextCategory)}
      onOpenStorage={() => changeView('storage')}
    />
  );

  return (
    // Both panels stay mounted once opened and the inactive one is hidden, so a switch keeps the module list's state.
    <LariTabs
      keepMounted
      level="secondary"
      extra={<SupportReportButton />}
      ariaLabel="System status views"
      activeId={view}
      onChange={(id) => changeView(id as SystemStatusViewId)}
      tabs={[
        {
          id: 'status',
          label: 'Status',
          children: overview('status'),
        },
        { id: 'services', label: 'Services', children: overview('services') },
        { id: 'operations', label: 'Operations', children: overview('operations') },
        {
          id: 'storage',
          label: 'Storage and health',
          children: <StorageHealthPanel />,
        },
        {
          id: 'modules',
          label: 'Modules',
          count: modules.length,
          children: (
            <ModulesPanel
              modules={modules}
              onModulesChange={onModulesChange}
              onError={onError}
              category={category}
              onCategoryChange={(next) => changeView('modules', next)}
            />
          ),
        },
      ]}
    />
  );
}
