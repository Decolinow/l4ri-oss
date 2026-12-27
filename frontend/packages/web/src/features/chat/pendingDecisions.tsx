import React from 'react';
import { ShieldCheck } from 'lucide-react';
import type { ChatTimelineItem, ToolCall } from '../../types';
import type { ChatDisplayEntry } from './AgentActionGroupView';
import { t } from '../../i18n';
import './decision.css';

export const decisionElementId = (toolId: string): string => `decision-${toolId}`;

export function goToDecision(toolId: string): void {
  const card = document.getElementById(decisionElementId(toolId));
  card?.scrollIntoView?.({ block: 'center' });
  card?.focus({ preventScroll: true });
}

/**
 * The calls waiting for a decision that sit inside a group of steps or a specialist's card: the message draws each one once,
 * at its own width, instead of leaving it at the bottom of the tree.
 */
export function findNestedPendingTools(entries: readonly ChatDisplayEntry[], toolCalls: readonly ToolCall[]): ToolCall[] {
  const found = new Map<string, ToolCall>();
  // The first delegation is the one the header of the answer names, so the card keeps it next to the one that asks.
  const visit = (item: ChatTimelineItem, nested: boolean, delegatedBy?: string) => {
    if (item.kind === 'delegation') {
      (item.children ?? []).forEach((child) => visit(child, true, delegatedBy ?? item.agentName));
    } else if (item.kind === 'tool' && nested) {
      const tool = toolCalls.find((candidate) => candidate.id === item.toolCallId);
      if (tool?.status === 'pending_approval') {
        found.set(tool.id, delegatedBy && tool.agentName && delegatedBy !== tool.agentName ? { ...tool, delegatedBy } : tool);
      }
    }
  };
  entries.forEach((entry) => {
    if (entry.kind === 'action-group') entry.items.forEach((item) => visit(item, true));
    else visit(entry.item, false);
  });
  return [...found.values()];
}

/** Stands in the tree where the decision was: the card itself is at the level of the message. */
export function DecisionLink({ toolId }: { toolId: string }) {
  return (
    <button type="button" className="decision-link" onClick={() => goToDecision(toolId)}>
      <ShieldCheck size={14} aria-hidden />
      <span>{t('Waiting for you')}</span>
      <span className="decision-link__go">{t('See the decision')}</span>
    </button>
  );
}
