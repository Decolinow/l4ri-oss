import { AdminAgent, AgentDelegationMode } from '../../types';
import { getAgentHierarchyLabel } from './AgentHierarchyTree';
import { Descriptions, Typography } from 'antd';
import { LariAlert } from '../../design-system/components/LariAlert';
import { humanize, toolRiskLabel } from '../../utils/labels';
import { DELEGATION_MODES } from './agentReasoning';
import { AgentNameList } from './AgentNameList';
import { t } from '../../i18n';

export function SharedAgentView({ agent, agents }: { agent: AdminAgent; agents: AdminAgent[] }) {
  const nameOf = (id: string) => agents.find((candidate) => candidate.id === id)?.name || id;
  const list = (items: string[] | undefined, noun: string, emptyLabel = '—') => <AgentNameList items={items || []} noun={noun} emptyLabel={emptyLabel} />;
  return <><Descriptions className="agent-shared-view" bordered column={{ xs: 1, sm: 2 }} size="small">
    <Descriptions.Item label={t('Name')}>{agent.name}</Descriptions.Item><Descriptions.Item label={t('Provider')}>{agent.chatClientName || '—'}</Descriptions.Item>
    <Descriptions.Item label={t('Model')}>{agent.modelId || '—'}</Descriptions.Item><Descriptions.Item label={t('Status')}>{agent.isEnabled ? t('Active') : t('Inactive')}</Descriptions.Item>
    <Descriptions.Item label={t('Agent role')}>{agent.kind ? humanize(agent.kind) : t('Shared')}</Descriptions.Item><Descriptions.Item label={t('Delegation mode')}>{t(DELEGATION_MODES.find((mode) => mode.value === (agent.delegationMode ?? AgentDelegationMode.Explicit))?.label ?? humanize(String(agent.delegationMode)))}</Descriptions.Item>
    <Descriptions.Item label={t('Hierarchy role')}>{getAgentHierarchyLabel(agent)}</Descriptions.Item>{agent.ownerModule && <Descriptions.Item label={t('Owner module')}>{agent.ownerModule}</Descriptions.Item>}
    <Descriptions.Item label={t('Temperature')}>{agent.temperature ?? t('Model default')}</Descriptions.Item><Descriptions.Item label={t('Top P / Top K')}>{`${agent.topP ?? t('default')} / ${agent.topK ?? t('default')}`}</Descriptions.Item>
    <Descriptions.Item label={t('Max tokens')}>{agent.maxOutputTokens ?? t('Model default')}</Descriptions.Item><Descriptions.Item label={t('Iteration limit')}>{agent.maxIterations ?? (agent.defaultMaxIterations ? t('Server limit ({limit})', { limit: agent.defaultMaxIterations }) : t('Server limit'))}</Descriptions.Item><Descriptions.Item label={t('Risk Level')}>{toolRiskLabel(agent.risk)}</Descriptions.Item>
    <Descriptions.Item label={t('Description')} span={2}>{agent.description}</Descriptions.Item><Descriptions.Item label={t('Requires Approval')}>{agent.requiresApproval ? t('Yes') : t('No')}</Descriptions.Item>
    <Descriptions.Item label={t('Required Roles')} span={2}>{(agent.requiredRoles || []).join(', ') || t('No restriction')}</Descriptions.Item>
    <Descriptions.Item label={t('System prompt')} span={2}><Typography.Paragraph>{agent.systemPrompt}</Typography.Paragraph></Descriptions.Item>
    <Descriptions.Item label={t('Tools ({total})', { total: (agent.toolNames || []).length })} span={2}>{list(agent.toolNames, t('tools'))}</Descriptions.Item>
    <Descriptions.Item label={t('Delegation to other agents')} span={2}>{list((agent.delegationTargetIds || []).map(nameOf), t('delegation targets'))}</Descriptions.Item><Descriptions.Item label={t('Delegated by')} span={2}>{list((agent.parentAgentIds || []).map(nameOf), t('delegating agents'), t('No visible parent agent'))}</Descriptions.Item>
    <Descriptions.Item label={t('Knowledge collections')} span={2}>{list(agent.knowledgeBases, t('knowledge collections'))}</Descriptions.Item><Descriptions.Item label={t('Tags')} span={2}>{list(agent.tags, t('tags'))}</Descriptions.Item>
  </Descriptions><LariAlert tone="note" heading={t('Shared agent')} className="agent-editor__readonly-note">{t('This agent is registered in code and shared by the system. It is available for reading in this organization, but cannot be edited or deleted through the admin console.')}</LariAlert> </>;
}




