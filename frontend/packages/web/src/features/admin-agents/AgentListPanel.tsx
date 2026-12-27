import { agentDisplayName } from '../../utils/agentName';
import React from 'react';
import { LariFormSelect as FormSelect, LariClampedText, LariDataTable as EntityTable, LariEmptyState } from '../../design-system/components';
import { AdminAgent, AgentKind, AgentProvider, ModuleStatus } from '../../types';
import { catalogDescription, catalogListHeader } from '../admin/catalogList';
import { moduleLabel } from './moduleNames';
import { LariCopyChip } from '../../design-system/components/LariCopyChip';
import { describeAgentUse } from './agentUse';
import { describeAgentModel, providerDisplayName, readableModelName } from './agentLabels';
import { AgentOverrideBadge } from './AgentOverrideBadge';
import { resetRowAction } from './ResetAgentButton';
import { DELETE_HOST_REASON } from './agentOverrides';
import { getAgentHierarchyLabel } from './AgentHierarchyTree';
import { Button, Flex, Tag, Typography } from 'antd';
import { LariStatusTag } from '../../design-system/components/LariStatusTag';
import { DeleteOutlined, EyeOutlined } from '@ant-design/icons';
import { AgentGlyph, TopologyGlyph } from './agentGlyphs';
import { t, tn } from '../../i18n';
import { AgentUsageLine } from './AgentUsageLine';
import { formatModuleName, normalizeProviderName } from './agentToolGroups';
import type { AgentSituation, useAgentListFilters } from './useAgentListFilters';
import type { AgentsViewId } from './AgentsTab';
import type { Dispatch, SetStateAction } from 'react';

/** The list of agents with its filters and row actions. */
export function AgentListPanel({
  agents,
  modules,
  agentProviders,
  filters,
  listLoading,
  setShowLimits,
  beginAgent,
  duplicateAgent,
  deleteAgent,
  resetHostAgentOverride,
  setTestedAgent,
  setHistoryAgent,
  setHierarchyFocus,
  changeView,
}: {
  agents: AdminAgent[];
  modules: ModuleStatus[];
  agentProviders: AgentProvider[];
  filters: ReturnType<typeof useAgentListFilters>;
  listLoading: boolean;
  setShowLimits: Dispatch<SetStateAction<boolean>>;
  beginAgent: (agent?: AdminAgent) => void;
  duplicateAgent: (agent: AdminAgent) => void;
  deleteAgent: (agent: AdminAgent) => Promise<void>;
  resetHostAgentOverride: (agent: AdminAgent) => Promise<void>;
  setTestedAgent: Dispatch<SetStateAction<AdminAgent | null>>;
  setHistoryAgent: Dispatch<SetStateAction<AdminAgent | null>>;
  setHierarchyFocus: Dispatch<SetStateAction<string>>;
  changeView: (next: AgentsViewId) => void;
}) {
  const { usage, agentRows, situation, setSituation, shownAgents } = filters;
  // The situation selector stands for the status chips the other catalog lists have.
  const { chipFilter: _chips, defaultChip: _chip, ...header } = catalogListHeader<AdminAgent>({
    noun: 'agents',
    searchText: (agent) => `${agent.name} ${agentDisplayName(agent.name)} ${agent.description} ${agent.chatClientName} ${agent.modelId}`,
    isEnabled: (agent) => agent.isEnabled,
    nameColumn: t('Agent'),
  });
  const moduleOf = (agent: AdminAgent) => {
    const key = agent.ownerModule?.trim().toLowerCase() ?? '';
    return key ? moduleLabel(key, modules.find((item) => item.name.toLowerCase() === key)?.displayName || formatModuleName(key)) : t('Platform');
  };
  const hierarchyCounts = (agent: AdminAgent) => {
    const parents = (agent.parentAgentIds || []).length;
    const children = (agent.childAgentIds || agent.delegationTargetIds || []).length;
    return `${tn(parents, '{count} parent', '{count} parents')} · ${tn(children, '{count} delegated', '{count} delegated')}`;
  };

  return (
    <>
      {agentRows.testSwitch}
      <EntityTable
        newLabel={t('New agent')}
        loading={listLoading}
        onNew={() => beginAgent()}
        items={shownAgents}
        groupBy={{ get: moduleOf, label: (name: string) => name, collapsible: true }}
        pageSize={100}
        getKey={(agent) => agent.id}
        onEdit={(agent) => beginAgent(agent)}
        onDelete={(agent) => deleteAgent(agent)}
        getRowLabel={(agent) => agent.name}
        canEdit={(agent) => !agent.isShared || agent.origin === 'host'}
        canDelete={(agent) => !agent.isShared}
        rowActions={(agent) => {
          if (agent.origin === 'host') {
            return [
              resetRowAction(agent, resetHostAgentOverride),
              {
                key: 'delete-host-agent',
                label: t('Delete'),
                icon: <DeleteOutlined aria-hidden />,
                danger: true,
                disabled: true,
                disabledReason: t(DELETE_HOST_REASON),
                onClick: () => undefined,
              },
            ];
          }
          // An agent that cannot be edited still has one visible primary action: open it to read.
          const delegation = (agent.delegationTargetIds?.length ?? 0) + (agent.parentAgentIds?.length ?? 0) > 0
            ? [{ key: 'delegation', label: t('See who delegates to whom'), icon: <TopologyGlyph />, onClick: () => { setHierarchyFocus(agentDisplayName(agent.name)); changeView('hierarchy'); } }]
            : [];
          const work = [
            { key: 'test', label: t('Test'), disabled: !agent.isEnabled, disabledReason: t('Turned off: nobody can use it.'), onClick: () => setTestedAgent(agent) },
            { key: 'history', label: t('History'), onClick: () => setHistoryAgent(agent) },
          ];
          return agent.isShared
            ? [{ key: 'view', label: t('View'), icon: <EyeOutlined aria-hidden />, primary: true, onClick: () => beginAgent(agent) }, ...work, ...delegation]
            : [...work, { key: 'duplicate', label: t('Duplicate'), onClick: () => duplicateAgent(agent) }, ...delegation];
        }}
        {...header}
        toolbarExtra={<Button onClick={() => setShowLimits(true)}>{t('Execution limits')}</Button>}
        filters={(
          <FormSelect aria-label={t('Which agents')} value={situation} onChange={(event) => setSituation(event.target.value as AgentSituation)}>
            <option value="enabled">{t('Enabled')}</option>
            <option value="disabled">{t('Disabled')}</option>
            {usage.size > 0 && <option value="never">{t('Never used')}</option>}
            <option value="all">{t('All agents')}</option>
          </FormSelect>
        )}
        emptyState={agents.length > 0 && situation !== 'all'
          ? <LariEmptyState title={t('Nothing matches')} description={t('No item matches the selected filter.')} action={{ label: t('Clear filters'), onClick: () => setSituation('all') }} />
          : undefined}
        expandedRow={(agent) => (
          <Flex gap="small" align="center" wrap>
            <LariCopyChip value={agent.id} display={t('Agent id')} label={t('Agent id')} />
            <Typography.Text type="secondary">{tn((agent.toolNames ?? []).length, '{count} tool', '{count} tools')} · {hierarchyCounts(agent)}</Typography.Text>
            {agent.kind === AgentKind.Module && agent.isCustomized && <Tag>{t('Customized module agent')}</Tag>}
          </Flex>
        )}
        columns={[
          {
            header: t('Agent'),
            sortValue: (agent) => agent.name,
            render: (agent) => (
              <div className="agent-list__cell">
                <AgentGlyph />
                <div className="agent-list__cell-text">
                  <div className="agent-list__title-row">
                    <Typography.Text strong title={agentDisplayName(agent.name) !== agent.name ? agent.name : undefined}>{agentDisplayName(agent.name)}</Typography.Text>
                    <AgentOverrideBadge agent={agent} />
                  </div>
                  <Typography.Text type="secondary"><LariClampedText text={catalogDescription(agent.description)} lines={3} maxWidth={340} /></Typography.Text>
                </div>
              </div>
            ),
          },
          {
            header: t('Provider / Model'),
            sortValue: (agent) => agent.chatClientName,
            render: (agent) => {
              // Display names first; the codes stay in the tooltip.
              const code = describeAgentModel(agent);
              const module = modules.find((item) => normalizeProviderName(item.name) === normalizeProviderName(agent.chatClientName));
              const modelName = agentProviders
                .find((item) => item.name === agent.chatClientName)
                ?.models.find((item) => item.id === agent.modelId)?.name;
              const [provider, ...rest] = describeAgentModel({
                ...agent,
                chatClientName: module?.displayName || providerDisplayName(agent.chatClientName ?? ''),
                modelId: modelName && modelName !== agent.modelId ? modelName : readableModelName(agent.modelId),
              }).split(" · ");
              return (
                <span className="agent-list__model" title={code}>
                  <span className="agent-list__model-line">{provider}</span>
                  {rest.length > 0 ? <span className="agent-list__model-line">{rest.join(" · ")}</span> : null}
                  <AgentUsageLine usage={usage.get(agent.id)} asksAlways={agent.requiresApproval} />
                </span>
              );
            },
          },
          {
            header: t('Hierarchy'),
            render: (agent) => (
              <div className="agent-list__hierarchy">
                <Tag>{getAgentHierarchyLabel(agent)}</Tag>
                {(() => {
                  const use = describeAgentUse(agent, agents);
                  // One that ran in the period is in use, whatever nothing here says about how it was reached.
                  if (use.unused && agent.isEnabled && (usage.get(agent.id)?.runsLast30Days ?? 0) > 0) return null;
                  return use.sentences.map((sentence) => <Typography.Text key={sentence} type={use.unused ? 'warning' : 'secondary'}>{sentence}</Typography.Text>);
                })()}
              </div>
            ),
          },
          {
            header: t('Status'),
            kind: 'status',
            sortValue: (agent) => (agent.isEnabled ? 1 : 0),
            render: (agent) => (
              <LariStatusTag status={agent.isEnabled ? 'Enabled' : 'Disabled'} labels={{ Enabled: t('Enabled'), Disabled: t('Disabled') }} />
            ),
          },
        ]}
      />
    </>
  );
}
