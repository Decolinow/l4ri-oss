import React, { useState } from 'react';
import { ModuleStatus } from '../../types';
import MemoryPolicyAdminPanel from './MemoryPolicyAdminPanel';
import MemoryPoliciesPanel from './MemoryPoliciesPanel';
import UserMemoriesPanel from './UserMemoriesPanel';
import MemoryGraphTab from './graph/MemoryGraphTab';
import { MEMORIES_READ_ALL_PERMISSION } from './graph/memoryGraphApi';
import { useCanUse } from '../admin/useCanUse';
import { Flex } from 'antd';
import { LariTabs } from '../../design-system/components/LariTabs';
import { t } from '../../i18n';

type MemoryAdminTab = 'user-memories' | 'settings' | 'advanced';
type MemoryAdvancedTab = 'templates' | 'graph';

/**
 * Memory admin section (R6.4): hosts the existing retention/governance policy
 * panel and the new agent-bindable memory policy templates panel.
 */
export default function MemoryAdminSection({
  modules,
  onNotice,
  onError,
}: {
  modules: ModuleStatus[];
  onNotice: (message: string) => void;
  onError: (message: string | null) => void;
}) {
  const can = useCanUse();
  // The list of every user's memories is refused without this permission, so the tab is not offered.
  const canManageAllMemories = can('lari.memories.manage_all');
  const [chosenTab, setActiveTab] = useState<MemoryAdminTab>('user-memories');
  const activeTab: MemoryAdminTab = chosenTab === 'user-memories' && !canManageAllMemories ? 'settings' : chosenTab;
  const [advancedTab, setAdvancedTab] = useState<MemoryAdvancedTab>('templates');
  const canReadOtherUsers = can(MEMORIES_READ_ALL_PERMISSION);

  // Who only manages agents reads the memory rules an agent may use.
  if (!can('lari.knowledge.manage')) {
    return <MemoryPoliciesPanel readOnly modules={modules} onNotice={onNotice} onError={onError} />;
  }

  return (
    <Flex vertical gap="middle">
      <LariTabs
        ariaLabel={t('Memory views')}
        activeId={activeTab}
        onChange={(id) => setActiveTab(id as MemoryAdminTab)}
        tabs={[
          ...(canManageAllMemories ? [{ id: 'user-memories', label: t('Saved memories') }] : []),
          { id: 'settings', label: t('Settings') },
          { id: 'advanced', label: t('Advanced') },
        ]}
      />
      {activeTab === 'user-memories' ? (
        <UserMemoriesPanel onNotice={onNotice} onError={onError} onOpenSettings={() => setActiveTab('settings')} />
      ) : activeTab === 'settings' ? (
        <MemoryPolicyAdminPanel modules={modules} onNotice={onNotice} onError={onError} />
      ) : (
        <>
          <LariTabs
            level="secondary"
            ariaLabel={t('Advanced memory views')}
            activeId={advancedTab}
            onChange={(id) => setAdvancedTab(id as MemoryAdvancedTab)}
            tabs={[{ id: 'templates', label: t('Templates') }, { id: 'graph', label: t('Graph') }]}
          />
          {advancedTab === 'templates'
            ? <MemoryPoliciesPanel modules={modules} onNotice={onNotice} onError={onError} />
            : <MemoryGraphTab canReadOtherUsers={canReadOtherUsers} onNotice={onNotice} onError={onError} />}
        </>
      )}
    </Flex>
  );
}






