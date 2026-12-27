import type { AdminAgent, AgentExecutionKind } from '../../types';
import { t } from '../../i18n';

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
const CLAUDE_MODEL = /^claude-(fable|opus|sonnet|haiku)-(\d{1,2})(?:-(\d{1,2}))?(?:-\d{8})?$/i;

/** A model id as its name where the id follows a known pattern ("claude-haiku-5-5" reads "Claude Haiku 5.5"); else the id. */
export function readableModelName(modelId: string | null | undefined): string {
  const match = CLAUDE_MODEL.exec(modelId ?? '');
  if (!match) return modelId ?? '';
  const [, family, major, minor] = match;
  return `Claude ${family.charAt(0).toUpperCase()}${family.slice(1).toLowerCase()} ${major}${minor ? `.${minor}` : ''}`;
}

const PROVIDER_NAMES: Readonly<Record<string, string>> = {
  anthropic: 'Anthropic', openai: 'OpenAI', openrouter: 'OpenRouter', ollama: 'Ollama', gemini: 'Google Gemini', google: 'Google', 'azure-openai': 'Azure OpenAI',
};

/** A provider as its company writes it; one not known here keeps the name it was given. */
export const providerDisplayName = (name: string): string => PROVIDER_NAMES[name.trim().toLowerCase()] ?? name;

export function describeAgentModel(agent: Pick<AdminAgent, 'executionKind' | 'chatClientName' | 'modelId' | 'providerConnectionId'>): string {
  if (agent.executionKind && agent.executionKind !== 'lari') {
    return [
      EXECUTION_KIND_LABELS[agent.executionKind] ?? agent.executionKind,
      agent.providerConnectionId || t('no connection'),
      agent.modelId || t('no model'),
    ].join(' · ');
  }
  const provider = (agent.chatClientName ?? '').trim();
  const model = (agent.modelId ?? '').trim();
  if (!provider && !model) return t('Automatic (set per organization)');
  return [provider, model].filter(Boolean).join(' · ');
}
