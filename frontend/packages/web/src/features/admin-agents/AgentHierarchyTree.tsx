import React, { useMemo, useRef, useState } from 'react';
import type { DataNode } from 'antd/es/tree';
import { AgentKind, AgentDelegationMode, AdminAgent } from '../../types';
import { Button, Card, Flex, Input, Space, Tag, Tree, Typography } from 'antd';
import { LariEmptyState } from '../../design-system/components/LariEmptyState';
import { LariStatusTag } from '../../design-system/components/LariStatusTag';
import { AgentGlyph, TopologyGlyph } from './agentGlyphs';
import { EXECUTION_KIND_LABELS } from './agentLabels';
import { msg, t, tn } from '../../i18n';
import { agentDisplayName } from '../../utils/agentName';
import { catalogDescription } from '../admin/catalogList';

export type AgentHierarchyRole = 'RootOrchestrator' | 'FirstLevel' | 'Delegator' | 'Intermediate' | 'DelegationOnly';

const targetIdsOf = (agent: AdminAgent): string[] => agent.childAgentIds || agent.delegationTargetIds || [];

export function getAgentHierarchyRole(agent: AdminAgent): AgentHierarchyRole {
  if (agent.hierarchyRole === 'RootOrchestrator' || agent.hierarchyRole === 'FirstLevel' || agent.hierarchyRole === 'Intermediate' || agent.hierarchyRole === 'DelegationOnly') return agent.hierarchyRole;
  if (agent.kind === AgentKind.BuiltInDefaultOrchestrator) return 'RootOrchestrator';
  if (agent.isDelegationOnly) return 'DelegationOnly';
  if (agent.isFirstLevel) return 'FirstLevel';
  const hasTargets = targetIdsOf(agent).length > 0;
  // Nobody delegates to this agent, so the orchestrator does not reach it as a first-level agent; if it delegates itself, say that.
  if (!(agent.parentAgentIds || []).length) return hasTargets ? 'Delegator' : 'FirstLevel';
  return hasTargets ? 'Intermediate' : 'DelegationOnly';
}

/** One vocabulary for the legend and the nodes (the Agents list and the editor summary use the same function). */
const ROLE_LABELS: Record<Exclude<AgentHierarchyRole, 'Delegator'>, string> = {
  RootOrchestrator: msg('Root orchestrator'),
  FirstLevel: msg('First-level agent'),
  Intermediate: msg('Delegator + specialist'),
  DelegationOnly: msg('Delegation-only'),
};

export function getAgentHierarchyLabel(agent: AdminAgent): string {
  const role = getAgentHierarchyRole(agent);
  return role === 'Delegator' ? t('Delegates to {total}', { total: targetIdsOf(agent).length }) : t(ROLE_LABELS[role]);
}

const LEGEND_ROLES = Object.keys(ROLE_LABELS) as Array<keyof typeof ROLE_LABELS>;

/** Tint class per role; the colours are antd tokens in App.css. A delegating agent without a parent is tinted like a first-level one. */
const roleClass = (role: AgentHierarchyRole) => `agent-hierarchy-role agent-hierarchy-role--${role === 'Delegator' ? 'FirstLevel' : role}`;

const isCliAgent = (agent: AdminAgent) => Boolean(agent.executionKind) && agent.executionKind !== 'lari';

/** The muted line under a name: how the agent finds its delegation targets ("Explicit · 2 targets", "All visible agents"). */
export function describeDelegation(agent: AdminAgent): string | null {
  const count = targetIdsOf(agent).length;
  switch (agent.delegationMode) {
    case AgentDelegationMode.AllVisibleAgents: return t('All visible agents');
    case AgentDelegationMode.FirstLevelAgents: return t('First-level agents');
    default: return count > 0 ? tn(count, 'Explicit · {count} target', 'Explicit · {count} targets') : null;
  }
}

/** Whether at least one visible agent delegates to another visible agent. */
export function hasDelegations(agents: AdminAgent[]): boolean {
  const ids = new Set(agents.map((agent) => agent.id));
  return agents.some((agent) => targetIdsOf(agent).some((id) => ids.has(id)));
}

export type HierarchyMarker = { kind: 'back' | 'also'; label: string };
export type HierarchyNode = DataNode & { agent: AdminAgent; marker?: HierarchyMarker; children?: HierarchyNode[] };

function flatten(nodes: HierarchyNode[]): HierarchyNode[] {
  return nodes.flatMap((node) => [node, ...flatten(node.children || [])]);
}

function filterNodes(nodes: HierarchyNode[], query: string): HierarchyNode[] {
  return nodes.flatMap((node) => {
    const children = filterNodes(node.children || [], query);
    const matches = `${node.agent.name} ${agentDisplayName(node.agent.name)} ${catalogDescription(node.agent.description)}`.toLowerCase().includes(query);
    return matches || children.length > 0 ? [{ ...node, children }] : [];
  });
}

/**
 * Every agent is placed once, under the first parent that lists it. A second parent gets a leaf marker ("also under X"),
 * and an agent that delegates to one of its own ancestors gets one too ("Delegates back to X"), so no edge is dropped
 * silently and the recursion still ends.
 */
export function buildHierarchy(agents: AdminAgent[]): HierarchyNode[] {
  const byId = new Map(agents.map((agent) => [agent.id, agent]));
  const byName = (left: AdminAgent, right: AdminAgent) => left.name.localeCompare(right.name);
  const childrenOf = (agent: AdminAgent) => targetIdsOf(agent)
    .map((id) => byId.get(id)).filter((candidate): candidate is AdminAgent => Boolean(candidate)).sort(byName);
  // An agent listed as a child of a visible agent is shown under that agent only, so the first-level
  // agents of the root orchestrator do not appear a second time at the top of the tree.
  const listedAsChild = new Set(agents.flatMap((agent) => childrenOf(agent).map((child) => child.id)));
  const roleRank = (agent: AdminAgent) => (getAgentHierarchyRole(agent) === 'RootOrchestrator' ? 0 : 1);
  const roots = agents.filter((agent) => !(agent.parentAgentIds || []).some((id) => byId.has(id)) && !listedAsChild.has(agent.id))
    .sort((left, right) => roleRank(left) - roleRank(right) || byName(left, right));
  const placedUnder = new Map<string, string>();
  const marker = (key: string, child: AdminAgent, level: number, kind: HierarchyMarker['kind'], label: string): HierarchyNode =>
    ({ key, title: child.name, agent: child, isLeaf: true, 'aria-level': level, marker: { kind, label } }) as HierarchyNode;
  const build = (agent: AdminAgent, ancestry: AdminAgent[], parent?: AdminAgent): HierarchyNode => {
    placedUnder.set(agent.id, parent?.name ?? '');
    const lineage = [...ancestry, agent];
    const children = childrenOf(agent).map((child): HierarchyNode => {
      if (lineage.some((ancestor) => ancestor.id === child.id)) {
        return marker(`back:${agent.id}:${child.id}`, child, lineage.length + 1, 'back', t('Delegates back to {name}', { name: agentDisplayName(child.name) }));
      }
      if (placedUnder.has(child.id)) {
        const first = placedUnder.get(child.id);
        return marker(`also:${agent.id}:${child.id}`, child, lineage.length + 1, 'also', first
          ? t('{name} · also under {parent}', { name: agentDisplayName(child.name), parent: agentDisplayName(first) })
          : t('{name} · also under the top level', { name: agentDisplayName(child.name) }));
      }
      return build(child, lineage, agent);
    });
    return { key: agent.id, title: agent.name, agent, children, 'aria-level': lineage.length } as HierarchyNode;
  };
  const top = roots.map((agent) => build(agent, []));
  // Agents reachable only through a cycle have no root of their own: list them too instead of dropping them.
  for (const agent of [...agents].sort(byName)) if (!placedUnder.has(agent.id)) top.push(build(agent, []));
  return top;
}

export function AgentHierarchyTree({
  agents,
  hiddenTests = 0,
  onSelect,
  onOpenAgents,
  initialQuery = '',
}: {
  /** Opens the tree already narrowed to one agent. */
  initialQuery?: string;
  agents: AdminAgent[];
  /** Test agents the list leaves out; the count says how many, so it matches the list. */
  hiddenTests?: number;
  onSelect: (agent: AdminAgent) => void;
  /** Shown as the next step of the empty states: back to the agent list, where delegation targets are edited. */
  onOpenAgents?: () => void;
}) {
  const nodes = useMemo(() => buildHierarchy(agents), [agents]);
  const nodesByKey = useMemo(() => new Map(flatten(nodes).map((node) => [String(node.key), node])), [nodes]);
  const [query, setQuery] = useState(initialQuery);
  const [collapsed, setCollapsed] = useState<ReadonlySet<string>>(new Set());
  // The key of the node the tree's own keyboard cursor is on, to open it with Enter or Space.
  const activeKey = useRef<string | null>(null);

  const searching = query.trim().length > 0;
  const visible = useMemo(() => (searching ? filterNodes(nodes, query.trim().toLowerCase()) : nodes), [nodes, query, searching]);
  const visibleCount = useMemo(() => flatten(visible).length, [visible]);
  const total = tn(agents.length, '{count} agent', '{count} agents');
  const parentKeys = useMemo(() => flatten(visible).filter((node) => (node.children || []).length > 0).map((node) => String(node.key)), [visible]);
  // A search shows every match with its ancestors open; otherwise only the nodes the user collapsed are closed.
  const expandedKeys = searching ? parentKeys : parentKeys.filter((key) => !collapsed.has(key));
  const hasTree = hasDelegations(agents);
  const presentRoles = new Set(agents.map((agent) => getAgentHierarchyRole(agent)));
  const open = (key: React.Key | null) => {
    const node = key === null ? undefined : nodesByKey.get(String(key));
    if (node) onSelect(node.agent);
  };

  return (
    <Card
      title={<Space><TopologyGlyph /> {t('Delegation hierarchy')}</Space>}
      extra={<Typography.Text type="secondary">{hiddenTests > 0 ? t('{agents} (+{count} tests)', { agents: total, count: hiddenTests }) : total}</Typography.Text>}
      aria-label={t('Delegation hierarchy')}
    >
      <Flex vertical gap="middle">
        <Typography.Paragraph className="agent-topology__intro">
          {t('First-level agents can be selected by the default orchestrator. Delegation-only agents are reached through a parent agent.')}
        </Typography.Paragraph>
        {agents.length === 0 && (
          <LariEmptyState
            title={t('No agents yet')}
            description={t('Agents you register appear here, with the agents they delegate to nested below them.')}
            action={onOpenAgents ? { label: t('Go to Agents'), onClick: onOpenAgents } : undefined}
          />
        )}
        {agents.length > 0 && !hasTree && (
          <LariEmptyState
            title={t('No delegations yet')}
            description={t("No agent delegates to another one, so every agent is listed on its own. Choose delegation targets in an agent's editor to build the hierarchy.")}
            action={onOpenAgents ? { label: t('Go to Agents'), onClick: onOpenAgents } : undefined}
          />
        )}
        {hasTree && (
          <div className="agent-topology__legend" role="group" aria-label={t('Agent roles')}>
            {LEGEND_ROLES.filter((role) => presentRoles.has(role)).map((role) => (
              <Tag key={role} className={roleClass(role)}>{t(ROLE_LABELS[role])}</Tag>
            ))}
          </div>
        )}
        {hasTree && (
          <Flex gap="small" wrap className="agent-topology__toolbar">
            <Input
              allowClear
              className="agent-topology__search"
              aria-label={t('Search agents')}
              placeholder={t('Search agents')}
              value={query}
              onChange={(event) => setQuery(event.target.value)}
            />
            <Button disabled={searching} onClick={() => setCollapsed(new Set())}>{t('Expand all')}</Button>
            <Button disabled={searching} onClick={() => setCollapsed(new Set(parentKeys))}>{t('Collapse all')}</Button>
          </Flex>
        )}
        {agents.length > 0 && searching && visibleCount === 0 && (
          <LariEmptyState title={t('No agent matches')} description={t('Nothing in the hierarchy matches "{query}".', { query: query.trim() })} />
        )}
        {agents.length > 0 && visibleCount > 0 && (
          // The tree is one tab stop and keeps its own cursor (arrow keys); Enter and Space open the agent under the cursor,
          // where the tree itself would only expand a node (Enter) or select it (Space).
          <div
            onKeyDownCapture={(event) => {
              if ((event.key === 'Enter' || event.key === ' ') && (event.target as HTMLElement).getAttribute('role') === 'tree' && activeKey.current !== null) {
                event.preventDefault();
                event.stopPropagation();
                open(activeKey.current);
              }
            }}
          >
            <Tree
              className="agent-hierarchy-tree"
              aria-label={t('Agent delegation hierarchy')}
              treeData={visible}
              showLine
              selectedKeys={[]}
              expandedKeys={expandedKeys}
              onExpand={(keys) => { if (!searching) setCollapsed(new Set(parentKeys.filter((key) => !keys.includes(key)))); }}
              onSelect={(_keys, info) => open(info.node.key)}
              {...{ onActiveChange: (key: React.Key | null) => { activeKey.current = key === null ? null : String(key); } }}
              titleRender={(node) => <HierarchyNodeBody node={node as HierarchyNode} />}
            />
          </div>
        )}
      </Flex>
    </Card>
  );
}

function HierarchyNodeBody({ node }: { node: HierarchyNode }) {
  const { agent, marker } = node;
  if (marker) {
    return (
      <div className="agent-hierarchy-node agent-hierarchy-node--marker" title={t('Open {name}', { name: agentDisplayName(agent.name) })}>
        <Typography.Text type="secondary" className="agent-hierarchy-node__line">{marker.label}</Typography.Text>
      </div>
    );
  }
  const disabled = agent.isEnabled === false;
  const meta = describeDelegation(agent);
  // The same name and description as the Agents list, so one agent never reads as two.
  const name = agentDisplayName(agent.name);
  const description = agent.description ? catalogDescription(agent.description) : '';
  return (
    <div className={`agent-hierarchy-node${disabled ? ' agent-hierarchy-node--disabled' : ''}`} title={t('Open {name}', { name })}>
      <div className="agent-hierarchy-node__row">
        <AgentGlyph />
        <div className="agent-hierarchy-node__text">
          <Typography.Text strong={!disabled} type={disabled ? 'secondary' : undefined} className="agent-hierarchy-node__line agent-hierarchy-node__name" title={name}>{name}</Typography.Text>
          {(meta || description) && (
            <div className="agent-hierarchy-node__sub">
              {meta && <Typography.Text type="secondary" className="agent-hierarchy-node__meta">{meta}</Typography.Text>}
              {description && (
                <Typography.Text type="secondary" className="agent-hierarchy-node__line agent-hierarchy-node__description" title={description}>
                  {description}
                </Typography.Text>
              )}
            </div>
          )}
        </div>
        <span className="agent-hierarchy-node__tags">
          <Tag className={`agent-hierarchy-node__role ${roleClass(getAgentHierarchyRole(agent))}`}>{getAgentHierarchyLabel(agent)}</Tag>
          {isCliAgent(agent) && <Tag title={EXECUTION_KIND_LABELS[agent.executionKind!] ?? agent.executionKind}>CLI</Tag>}
          {disabled && <LariStatusTag status="Disabled" labels={{ Disabled: t('Disabled') }} />}
        </span>
      </div>
    </div>
  );
}
