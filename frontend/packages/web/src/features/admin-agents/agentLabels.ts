import type { AdminAgent, AgentExecutionKind } from '../../types';
import { humanize } from '../../utils/labels';

/** Display names of the execution types; an unknown one falls back to its raw value. */
export const EXECUTION_KIND_LABELS: Record<AgentExecutionKind, string> = {
  lari: 'Lari',
  'claude-code': 'Claude Code',
  codex: 'Codex',
  opencode: 'OpenCode',
};

/**
 * The "Provider / Model" cell of the Agents list. Only the parts that exist are joined, so an agent with no provider and no
 * model (the DefaultAgent resolves both per tenant at run time) never shows a stray separator or "no model".
 */
export function describeAgentModel(agent: Pick<AdminAgent, 'executionKind' | 'chatClientName' | 'modelId' | 'providerConnectionId'>): string {
  if (agent.executionKind && agent.executionKind !== 'lari') {
    return [
      EXECUTION_KIND_LABELS[agent.executionKind] ?? agent.executionKind,
      agent.providerConnectionId || 'no connection',
      agent.modelId || 'no model',
    ].join(' · ');
  }
  const provider = (agent.chatClientName ?? '').trim();
  const model = (agent.modelId ?? '').trim();
  if (!provider && !model) return 'Automatic (set per tenant)';
  return [provider, model].filter(Boolean).join(' · ');
}

/**
 * A permission id (`lari.tools.execute`) as words for a tag ("Tools · Execute"). The id itself stays in the tag's tooltip,
 * so the operator who needs it can still read it.
 */
export function permissionLabel(permission: string): string {
  const segments = permission.split('.').filter(Boolean);
  const meaningful = segments.length > 1 && segments[0].toLowerCase() === 'lari' ? segments.slice(1) : segments;
  const words = meaningful.map((segment) => humanize(segment));
  return words.length > 0 ? words.join(' · ') : permission;
}
