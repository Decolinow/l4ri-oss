import type { AdminAgent } from '../../types';
import { AgentKind } from '../../types';
import { t } from '../../i18n';
import { agentDisplayName } from '../../utils/agentName';

const CHANNELS = [['web', 'Web'], ['whatsapp', 'WhatsApp'], ['alexa', 'Alexa'], ['api', 'API']] as const;

export interface AgentUse {
  /** How the agent is reached, one sentence each. */
  sentences: string[];
  /** Nothing delegates to it and no channel can reach it. */
  unused: boolean;
}

/** How people and other agents reach a saved agent: who delegates to it, the orchestrator, and the channels it serves. */
export function describeAgentUse(agent: AdminAgent, agents: readonly AdminAgent[]): AgentUse {
  const delegators = agents
    .filter((candidate) => candidate.id !== agent.id && candidate.isEnabled
      && (candidate.delegationTargetIds ?? candidate.childAgentIds ?? []).includes(agent.id))
    .map((candidate) => agentDisplayName(candidate.name));
  const disabled = new Set((agent.disabledChannels ?? []).map((channel) => channel.toLowerCase()));
  // A delegation-only agent is never picked directly, and the root orchestrator is what the channels talk to.
  const channels = agent.isDelegationOnly ? [] : CHANNELS.filter(([id]) => !disabled.has(id)).map(([, label]) => label);
  const unused = !agent.isEnabled
    || (delegators.length === 0 && channels.length === 0 && agent.kind !== AgentKind.BuiltInDefaultOrchestrator);
  if (!agent.isEnabled) return { sentences: [t('Turned off: nobody can use it.')], unused };
  const sentences = [
    delegators.length > 0 ? t('Delegated by {names}', { names: delegators.join(', ') }) : '',
    channels.length > 0 ? t('Answers on {channels}', { channels: channels.join(', ') }) : '',
  ].filter(Boolean);
  return {
    sentences: unused ? [t('Nobody uses it: give it to an agent that delegates, or open a channel.')] : sentences,
    unused,
  };
}
