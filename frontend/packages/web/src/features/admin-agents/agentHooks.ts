import { AdminAgentHook, AdminTool, AgentHookActionType, ToolRisk } from '../../types';
import { msg, t } from '../../i18n';

/** Limits enforced by the server; the editor checks them first so the user sees the problem inline. */
export const MAX_HOOKS_PER_AGENT = 10;
export const MAX_HOOK_NAME_LENGTH = 100;
export const MAX_HOOK_CONDITION_LENGTH = 512;
export const MAX_HOOK_ARGUMENTS_BYTES = 8 * 1024;

/**
 * Event types an authored hook can use. `OutputDeltaProduced` and `ReasoningDeltaProduced` are published once per
 * streamed chunk, so the server rejects them for hooks authored over HTTP and the editor does not offer them.
 */
export const HOOK_EVENT_TYPES: string[] = [
  'RunCreated',
  'RunStarted',
  'AgentStarted',
  'ContextAssemblyStarted',
  'RetrievalCompleted',
  'ModelRequestStarted',
  'ToolCallRequested',
  'ApprovalRequested',
  'ToolCallStarted',
  'ToolCallProgressed',
  'ToolCallCompleted',
  'DelegationStarted',
  'DelegationCompleted',
  'UsageRecorded',
  'ArtifactProduced',
  'RunCompleted',
  'RunFailed',
  'RunCancelled',
  'ToolAuthorizationDenied',
  'BudgetExceeded',
  'BudgetAlert',
  'ContextCompacted',
  'ContextLimitExceeded',
  'SkillActivated',
  'SkillSearchPerformed',
  'DomainStageCompleted',
  'CitationsRecorded',
  'AttachmentsStaged',
  // Only the request happens inside the run's turn. The later background action events are published after the run
  // may have ended, outside any hook context, so a hook cannot be bound to them.
  'BackgroundActionRequested',
];

export const HOOK_ACTION_LABELS: Record<AgentHookActionType, string> = {
  ExecuteTool: msg('Run a tool'),
  BashCommand: msg('Server command (bash)'),
  Script: msg('Server command (script)'),
};

export const HOOK_CONDITION_HINT = msg(
  "Optional. Fields: message, agent, type, tool. Operators: ==, !=, contains, startswith, endswith. Combine with and, or, not and parentheses, for example: tool == 'search_documents' and message contains 'error'."
);

/** One row of the hook editor. `argumentsText` is the raw JSON the user typed. */
export interface AgentHookDraft {
  name: string;
  eventType: string;
  actionType: AgentHookActionType;
  target: string;
  isEnabled: boolean;
  condition: string;
  argumentsText: string;
}

export interface AgentHookPayload {
  name: string;
  eventType: string;
  actionType: AgentHookActionType;
  target: string;
  isEnabled: boolean;
  condition: string | null;
  arguments: Record<string, unknown> | null;
}

export function emptyHookDraft(): AgentHookDraft {
  return {
    name: '',
    eventType: 'RunCompleted',
    actionType: 'ExecuteTool',
    target: '',
    isEnabled: true,
    condition: '',
    argumentsText: '',
  };
}

export function hookToDraft(hook: AdminAgentHook): AgentHookDraft {
  const hasArguments = hook.arguments && Object.keys(hook.arguments).length > 0;
  return {
    name: hook.name,
    eventType: hook.eventType,
    actionType: hook.actionType,
    target: hook.target,
    isEnabled: hook.isEnabled,
    condition: hook.condition ?? '',
    argumentsText: hasArguments ? JSON.stringify(hook.arguments, null, 2) : '',
  };
}

/** A tool a hook may run: a tool whose call needs approval is refused by the runtime on every event. */
export function isHookableTool(tool: AdminTool): boolean {
  return !tool.requiresApproval && tool.risk !== ToolRisk.Destructive && tool.risk !== ToolRisk.Privileged;
}

/** Parses the arguments text. Empty text means no arguments. Returns an error message for anything else. */
export function parseHookArguments(text: string): { value: Record<string, unknown> | null; error?: string } {
  const trimmed = text.trim();
  if (!trimmed) return { value: null };
  if (new TextEncoder().encode(trimmed).length > MAX_HOOK_ARGUMENTS_BYTES) {
    return { value: null, error: t('Arguments are larger than {max} KiB.', { max: MAX_HOOK_ARGUMENTS_BYTES / 1024 }) };
  }
  let parsed: unknown;
  try {
    parsed = JSON.parse(trimmed);
  } catch {
    return { value: null, error: t('Arguments must be valid JSON.') };
  }
  if (parsed === null || typeof parsed !== 'object' || Array.isArray(parsed)) {
    return { value: null, error: t('Arguments must be a JSON object.') };
  }
  return { value: parsed as Record<string, unknown> };
}

/** Checks the draft rows; the server repeats every check. Returns the first problem, or null. */
export function validateHookDrafts(drafts: AgentHookDraft[]): string | null {
  if (drafts.length > MAX_HOOKS_PER_AGENT) {
    return t('An agent can have at most {max} hooks.', { max: MAX_HOOKS_PER_AGENT });
  }
  const seen = new Set<string>();
  for (let index = 0; index < drafts.length; index += 1) {
    const draft = drafts[index];
    const label = draft.name.trim() || t('Hook {number}', { number: index + 1 });
    const name = draft.name.trim();
    if (!name) return t('{label}: a name is required.', { label });
    if (name.length > MAX_HOOK_NAME_LENGTH) return t('{label}: the name is longer than {max} characters.', { label, max: MAX_HOOK_NAME_LENGTH });
    if (seen.has(name.toLowerCase())) return t('{label}: names must be unique within the agent.', { label });
    seen.add(name.toLowerCase());
    if (!draft.target) return draft.actionType === 'ExecuteTool'
      ? t('{label}: choose a tool.', { label })
      : t('{label}: choose a command.', { label });
    if (draft.condition.trim().length > MAX_HOOK_CONDITION_LENGTH) {
      return t('{label}: the condition is longer than {max} characters.', { label, max: MAX_HOOK_CONDITION_LENGTH });
    }
    if (draft.actionType === 'ExecuteTool') {
      const parsed = parseHookArguments(draft.argumentsText);
      if (parsed.error) return t('{label}: {error}', { label, error: parsed.error });
    }
  }
  return null;
}

/** Converts valid draft rows into the request shape. Command hooks never carry arguments. */
export function draftsToPayload(drafts: AgentHookDraft[]): AgentHookPayload[] {
  return drafts.map((draft) => ({
    name: draft.name.trim(),
    eventType: draft.eventType,
    actionType: draft.actionType,
    target: draft.target,
    isEnabled: draft.isEnabled,
    condition: draft.condition.trim() ? draft.condition.trim() : null,
    arguments: draft.actionType === 'ExecuteTool' ? parseHookArguments(draft.argumentsText).value : null,
  }));
}
