import { AdminAgent, AgentDelegationMode, ToolRisk } from '../../types';
import { getAgentHierarchyLabel } from './AgentHierarchyTree';
import { Descriptions, Typography } from 'antd';
import { LariAlert } from '../../design-system/components/LariAlert';
import { humanize, toolRiskLabel } from '../../utils/labels';
import { DELEGATION_MODES } from './agentReasoning';
import { AgentNameList } from './AgentNameList';

export function SharedAgentView({ agent, agents }: { agent: AdminAgent; agents: AdminAgent[] }) {
  const nameOf = (id: string) => agents.find((candidate) => candidate.id === id)?.name || id;
  const list = (items: string[] | undefined, noun: string, emptyLabel = '—') => <AgentNameList items={items || []} noun={noun} emptyLabel={emptyLabel} />;
  return <><Descriptions className="agent-shared-view" bordered column={{ xs: 1, sm: 2 }} size="small">
    <Descriptions.Item label="Name">{agent.name}</Descriptions.Item><Descriptions.Item label="Provider">{agent.chatClientName || '—'}</Descriptions.Item>
    <Descriptions.Item label="Model">{agent.modelId || '—'}</Descriptions.Item><Descriptions.Item label="Status">{agent.isEnabled ? 'Active' : 'Inactive'}</Descriptions.Item>
    <Descriptions.Item label="Agent role">{agent.kind ? humanize(agent.kind) : 'Shared'}</Descriptions.Item><Descriptions.Item label="Delegation mode">{DELEGATION_MODES.find((mode) => mode.value === (agent.delegationMode ?? AgentDelegationMode.Explicit))?.label ?? humanize(String(agent.delegationMode))}</Descriptions.Item>
    <Descriptions.Item label="Hierarchy role">{getAgentHierarchyLabel(agent)}</Descriptions.Item>{agent.ownerModule && <Descriptions.Item label="Owner module">{agent.ownerModule}</Descriptions.Item>}
    <Descriptions.Item label="Temperature">{agent.temperature ?? 'Model default'}</Descriptions.Item><Descriptions.Item label="Top P / Top K">{`${agent.topP ?? 'default'} / ${agent.topK ?? 'default'}`}</Descriptions.Item>
    <Descriptions.Item label="Max tokens">{agent.maxOutputTokens ?? 'Model default'}</Descriptions.Item><Descriptions.Item label="Risk Level">{toolRiskLabel(ToolRisk[agent.risk])}</Descriptions.Item>
    <Descriptions.Item label="Description" span={2}>{agent.description}</Descriptions.Item><Descriptions.Item label="Requires Approval">{agent.requiresApproval ? 'Yes' : 'No'}</Descriptions.Item>
    <Descriptions.Item label="Required Roles" span={2}>{(agent.requiredRoles || []).join(', ') || 'No restriction'}</Descriptions.Item>
    <Descriptions.Item label="System prompt" span={2}><Typography.Paragraph>{agent.systemPrompt}</Typography.Paragraph></Descriptions.Item>
    <Descriptions.Item label={`Tools (${(agent.toolNames || []).length})`} span={2}>{list(agent.toolNames, 'tools')}</Descriptions.Item>
    <Descriptions.Item label="Delegation to other agents" span={2}>{list((agent.delegationTargetIds || []).map(nameOf), 'delegation targets')}</Descriptions.Item><Descriptions.Item label="Delegated by" span={2}>{list((agent.parentAgentIds || []).map(nameOf), 'delegating agents', 'No visible parent agent')}</Descriptions.Item>
    <Descriptions.Item label="Knowledge collections" span={2}>{list(agent.knowledgeBases, 'knowledge collections')}</Descriptions.Item><Descriptions.Item label="Tags" span={2}>{list(agent.tags, 'tags')}</Descriptions.Item>
  </Descriptions><LariAlert tone="note" heading="Shared agent" className="agent-editor__readonly-note">This agent is registered in code and shared by the system. It is available for reading in this tenant, but cannot be edited or deleted through the admin console.</LariAlert> </>;
}




