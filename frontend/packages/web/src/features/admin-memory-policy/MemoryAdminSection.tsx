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

type MemoryAdminTab = 'governance' | 'templates' | 'user-memories' | 'graph';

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
  const [activeTab, setActiveTab] = useState<MemoryAdminTab>('governance');
  const canReadOtherUsers = useCanUse()(MEMORIES_READ_ALL_PERMISSION);

  return (
    <Flex vertical gap="middle">
      <LariTabs
        ariaLabel="Memory views"
        activeId={activeTab}
        onChange={(id) => setActiveTab(id as MemoryAdminTab)}
        tabs={[
          { id: 'governance', label: 'Governance' },
          { id: 'templates', label: 'Templates' },
          { id: 'user-memories', label: 'User memories' },
          { id: 'graph', label: 'Graph' },
        ]}
      />
      {activeTab === 'governance' ? (
        <MemoryPolicyAdminPanel modules={modules} onNotice={onNotice} onError={onError} />
      ) : activeTab === 'templates' ? (
        <MemoryPoliciesPanel modules={modules} onNotice={onNotice} onError={onError} />
      ) : activeTab === 'graph' ? (
        <MemoryGraphTab canReadOtherUsers={canReadOtherUsers} onNotice={onNotice} onError={onError} />
      ) : (
        <UserMemoriesPanel onNotice={onNotice} onError={onError} />
      )}
    </Flex>
  );
}






