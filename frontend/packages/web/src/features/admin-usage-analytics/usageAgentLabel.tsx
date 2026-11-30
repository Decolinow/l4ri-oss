import React from 'react';
import { Tooltip } from 'antd';

/** What the usage report says about an agent: its id, and the name and deleted flag the server resolved. */
export interface UsageAgentRef {
  agentId?: string | null;
  /** The current name, or the name the usage rows carried when the agent no longer exists; null when nobody knows it. */
  agentName?: string | null;
  /** True when the agent is no longer in the agent store. */
  deleted?: boolean;
}

/** Usage that no agent or no user caused (a re-index by the system, an admin search) stays visible in its own row. */
export const UNATTRIBUTED_AGENT_LABEL = 'Unattributed (no agent)';

/** The first characters of an id: enough to tell two unknown agents apart, never a whole guid. */
export const shortId = (id: string): string => (id.length <= 8 ? id : id.slice(0, 8));

export interface UsageAgentLabel {
  /** The text of the label: a name, "unknown agent 3f2a9c1d" or the unattributed bucket. Never a bare id. */
  text: string;
  /** Shown muted with a "(deleted)" suffix. */
  deleted: boolean;
  /** The full id, for the tooltip; undefined for the unattributed bucket. */
  id?: string;
}

/**
 * The label of an agent in the usage screens: the name the server resolved (the current one, or the snapshot of a deleted
 * agent), else "unknown agent" and the short id. A raw id is never the label; it stays in the tooltip.
 */
export function describeUsageAgent(ref: UsageAgentRef): UsageAgentLabel {
  const id = ref.agentId || undefined;
  if (!id) return { text: UNATTRIBUTED_AGENT_LABEL, deleted: false };
  const name = ref.agentName?.trim();
  return {
    text: name ? name : `unknown agent ${shortId(id)}`,
    deleted: Boolean(ref.deleted),
    id,
  };
}

/** The agent cell of a usage table: the label, muted with "(deleted)" when the agent is gone, the id in the tooltip. */
export function UsageAgentCell({ agent }: { agent: UsageAgentRef }) {
  const label = describeUsageAgent(agent);
  const content = (
    <span className={label.deleted ? 'usage-agent usage-agent--deleted' : 'usage-agent'} data-deleted={label.deleted ? 'true' : undefined}>
      {label.text}
      {label.deleted && label.id && ' (deleted)'}
    </span>
  );
  return label.id ? <Tooltip title={`Agent id ${label.id}`}>{content}</Tooltip> : content;
}
