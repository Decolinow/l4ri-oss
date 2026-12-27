import type { AdminAgent, AdminBudget, BudgetScope, UserAccessProfile } from '../../types';
import { shortId } from '../../utils/userLabels';
import { msg, t } from '../../i18n';

export { shortId };

const GUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

/** The agent a budget is scoped to: its name, or "unknown agent" and the short id when the agent no longer exists. Never the raw id. */
export function budgetAgentLabel(agentId: string, agents: Pick<AdminAgent, 'id' | 'name'>[]): string {
  const name = agents.find((agent) => agent.id === agentId)?.name;
  return name ? name : t('unknown agent {id}', { id: shortId(agentId) });
}

/** The user a budget is scoped to: the display name or user name, the id when it is a readable name, "unknown user" for a bare guid. */
export function budgetUserLabel(userId: string, users: Pick<UserAccessProfile, 'userId' | 'userName' | 'displayName'>[]): string {
  const user = users.find((candidate) => candidate.userId === userId);
  const name = user?.displayName || user?.userName;
  if (name) return name;
  return GUID.test(userId) ? t('unknown user {id}', { id: shortId(userId) }) : userId;
}

/** The period as it reads inside a sentence about a budget. */
export const PERIOD_ADJECTIVES: Record<AdminBudget['period'], string> = {
  Daily: msg('daily'),
  Weekly: msg('weekly'),
  Monthly: msg('monthly'),
  Lifetime: msg('lifetime'),
};

export interface BudgetLabelParts {
  scope: BudgetScope;
  /** The label of the user (User scope) or agent (Agent scope) the budget is scoped to. */
  target?: string | null;
  period: AdminBudget['period'];
  /** The formatted limit, for example "1,000,000 tokens" or "$5.00". */
  limit: string;
}

/**
 * A budget has no name: it is described by its scope and its limit, for example "Tenant monthly, 1,000,000 tokens" or
 * "User ada weekly, $5.00". The budget id is never part of it; it belongs in a tooltip.
 */
export function describeBudgetLabel({ scope, target, period, limit }: BudgetLabelParts): string {
  const owner = scope === 'Tenant' ? t('Organization') : `${t(scope)} ${target ?? ''}`.trim();
  return t('{owner} {period}, {limit}', { owner, period: t(PERIOD_ADJECTIVES[period]), limit });
}
