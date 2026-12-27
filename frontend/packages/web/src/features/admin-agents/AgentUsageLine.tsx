import React from 'react';
import { LariStatusTag } from '../../design-system/components/LariStatusTag';
import { t, tn } from '../../i18n';
import { interfaceRelativeTimeFormat } from '../../utils/formatting';

/** What `/api/admin/agents/usage` says about one agent. */
export interface AgentUsage {
  agentId: string;
  toolsNeedingApproval: number;
  /** False when the server cannot tell who ran what. */
  known: boolean;
  lastRunAt?: string | null;
  runsLast30Days: number;
}

export function isNeverUsed(usage: AgentUsage | undefined): boolean {
  return Boolean(usage?.known && !usage.lastRunAt);
}

const DAY_MS = 86_400_000;

/** Whether the agent asks before acting and whether anybody uses it. */
export function AgentUsageLine({ usage, asksAlways, now = Date.now() }: { usage?: AgentUsage; asksAlways?: boolean; now?: number }) {
  if (!usage) return null;
  const approval = asksAlways
    ? t('Asks approval for everything')
    : tn(usage.toolsNeedingApproval, '{count} asks approval', '{count} ask approval');
  const last = usage.lastRunAt
    ? t('used {when}', { when: interfaceRelativeTimeFormat({ numeric: 'auto' }).format(-Math.floor((now - Date.parse(usage.lastRunAt)) / DAY_MS), 'day') })
    : null;
  return (
    <span className="agent-list__model-line">
      {[approval, last, usage.known && last ? tn(usage.runsLast30Days, '{count} run in 30 days', '{count} runs in 30 days') : null]
        .filter(Boolean).join(' · ')}
      {isNeverUsed(usage) && <> <LariStatusTag status="NeverUsed" tone="warning" labels={{ NeverUsed: t('Never used') }} /></>}
    </span>
  );
}
