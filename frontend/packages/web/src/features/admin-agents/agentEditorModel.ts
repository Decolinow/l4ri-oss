import { AdminAgent, AgentKind } from '../../types';
import { getAgentHierarchyLabel } from './AgentHierarchyTree';

/**
 * The summary at the top of the agent editor: where the agent comes from, where it sits in the hierarchy and who it
 * delegates to, as data. The long name lists stay out of the sentence; the editor shows them on demand.
 */
export type AgentEditorOrigin = 'new' | 'host' | 'module' | 'tenant';

export interface AgentEditorSummaryModel {
  origin: AgentEditorOrigin;
  /** The first words of the summary: "Defined by the host", "Module default", the hierarchy label of a tenant agent. */
  heading: string;
  /** The tenant changed something the host or the module library defines. */
  customized: boolean;
  /** "Root orchestrator", "First-level agent", ... (empty for a new agent). */
  roleLabel: string;
  /** "first-level route" or "delegated by 2 agents". */
  /** "first-level route" or "delegated by 2 agents"; empty when the role label already says it. */
  routeText: string;
  parents: string[];
  targets: string[];
  /** Short sentences (one idea each) for the "What does this mean?" disclosure. */
  help: string[];
}

const plural = (count: number, one: string, many = `${one}s`) => `${count} ${count === 1 ? one : many}`;

/** "a, b, c and 7 more" for a sentence that must not carry a whole list. */
export function summarizeNames(names: string[], max = 3): string {
  if (names.length <= max) return names.join(', ');
  return `${names.slice(0, max).join(', ')} and ${names.length - max} more`;
}

/** The "can delegate to N agents" part of the summary line (empty when the agent delegates to nobody). */
export function delegationSentence(count: number): string {
  return count > 0 ? `can delegate to ${plural(count, 'agent')}` : 'delegates to no agent';
}

/** The whole summary as one line, as screen readers and tests read it. */
export function summaryLine(model: AgentEditorSummaryModel): string {
  const lead = model.customized
    ? `${model.heading}, customized for this tenant`
    : model.heading;
  return [lead, model.roleLabel && model.roleLabel !== model.heading ? model.roleLabel : '', model.routeText, delegationSentence(model.targets.length)]
    .filter(Boolean)
    .join(' · ');
}

const HOST_HELP = [
  'The host sets this agent’s defaults.',
  'What you change is saved for this tenant only.',
  'Fields you leave alone keep following the host.',
  'Reset to default erases your changes.',
  'The name is fixed. Disable the agent instead of deleting it.',
];

const MODULE_HELP = [
  'Prompt, model, tools, delegation, knowledge and policies are tenant overrides.',
  'Reset restores the module library default.',
  'The enabled or disabled state is kept on reset.',
];

const NEW_HELP = [
  'Leave Delegation targets empty for a first-level agent.',
  'Select agents below to let this agent call them.',
  'After saving, the Hierarchy tab shows where it sits.',
];

export function buildAgentEditorSummary(
  agent: AdminAgent | null,
  agents: AdminAgent[],
  isHost: boolean
): AgentEditorSummaryModel {
  if (!agent) {
    return {
      origin: 'new',
      heading: 'New agent',
      customized: false,
      roleLabel: '',
      routeText: 'first-level route until another agent delegates to it',
      parents: [],
      targets: [],
      help: NEW_HELP,
    };
  }
  const nameOf = (id: string) => agents.find((candidate) => candidate.id === id)?.name || id;
  const parents = (agent.parentAgentIds || []).map(nameOf);
  const targets = (agent.childAgentIds || agent.delegationTargetIds || []).map(nameOf);
  const roleLabel = getAgentHierarchyLabel(agent);
  const routeText = parents.length > 0 ? `delegated by ${plural(parents.length, 'agent')}` : 'first-level route';
  if (isHost) {
    return { origin: 'host', heading: 'Defined by the host', customized: agent.isCustomized === true, roleLabel, routeText, parents, targets, help: HOST_HELP };
  }
  if (agent.kind === AgentKind.Module) {
    return {
      origin: 'module',
      heading: agent.isCustomized ? 'Customized module agent' : 'Module default',
      customized: false,
      roleLabel,
      routeText,
      parents,
      targets,
      help: MODULE_HELP,
    };
  }
  // The role already says "first-level" for a tenant agent nobody delegates to, so only a parent adds a route.
  return { origin: 'tenant', heading: roleLabel, customized: false, roleLabel, routeText: parents.length > 0 ? routeText : '', parents, targets, help: [] };
}
