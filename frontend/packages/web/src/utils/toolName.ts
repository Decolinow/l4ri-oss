import { t, msg } from '../i18n';
import { agentDisplayName } from './agentName';
/**
 * Tools an administrator registers in Integrations are exposed to models under a technical name: `api_` or `mcp_`, the tool name and
 * a 12-character id suffix (MCP tools add `_` and an 8-character hash), for example `api_issue_refund_01a2144487f9`. This returns
 * the readable name a person recognises ("Issue refund"); a name that is not of that shape (a built-in tool such as `generate_guid`)
 * is returned unchanged. The technical name stays available as `technical`.
 */
export interface ToolDisplay {
  /** What the screen shows. */
  label: string;
  /** The exposed name the model and the run trace use. */
  technical: string;
  /** True when `label` differs from `technical`. */
  isFriendly: boolean;
}

const EXPOSED_NAME = /^(?:api|mcp)_(.+?)_[0-9a-f]{12}(?:_[0-9a-f]{8})?$/i;
/** The function a model calls to hand work to another agent; the rest of the name is that agent's. */
const DELEGATION_NAME = /^delegate_to_(.+)$/i;

// The runtime's own tools are named by every host, in words.
const registeredNames = new Map<string, string>([
  ['read_skill', msg('Read a skill')],
  ['save_memory', msg('Save a memory')],
  ['search_memory', msg('Search memories')],
  ['delete_memory', msg('Delete a memory')],
]);

/** The host's own words for its tools ("create_card" shown as "Create a card"), used wherever a tool is named. Call before rendering. */
export function registerToolNames(names: Readonly<Record<string, string>>): void {
  Object.entries(names).forEach(([technical, label]) => registeredNames.set(technical, label));
}

export function toolDisplay(toolName: string | null | undefined): ToolDisplay {
  const technical = toolName ?? '';
  const registered = registeredNames.get(technical);
  if (registered) return { label: t(registered), technical, isFriendly: true };
  const delegation = DELEGATION_NAME.exec(technical);
  if (delegation) {
    const agent = delegation[1].replace(/[_\s]+/g, ' ').trim();
    if (agent) return { label: t('Delegate to {agent}', { agent: agentDisplayName(agent) }), technical, isFriendly: true };
  }
  const match = EXPOSED_NAME.exec(technical);
  if (!match) return { label: technical, technical, isFriendly: false };
  const words = match[1].replace(/[_\s]+/g, ' ').trim();
  const label = words ? words.charAt(0).toUpperCase() + words.slice(1) : technical;
  return { label, technical, isFriendly: label !== technical };
}

/** The readable name of a tool as plain text (for sentences, dialog titles and accessible names). */
export function toolLabel(toolName: string | null | undefined): string {
  return toolDisplay(toolName).label;
}

// The built-in file tools, whose names are English words even once the underscores are gone.
const BUILT_IN_PLAIN: Readonly<Record<string, string>> = {
  write_file: msg('Write a file'),
  replace_text: msg('Replace text in a file'),
  move: msg('Move a file'),
  delete_file: msg('Delete a file'),
};

/** For screens read by people who approve: never the technical name, so a built-in such as `send_email` reads "Send email". */
export function plainToolLabel(toolName: string | null | undefined): string {
  const display = toolDisplay(toolName);
  const builtIn = BUILT_IN_PLAIN[display.technical];
  if (builtIn && !display.isFriendly) return t(builtIn);
  if (display.isFriendly || !display.label.includes('_')) return display.label;
  const words = display.label.replace(/_+/g, ' ').trim();
  return words ? words.charAt(0).toUpperCase() + words.slice(1) : display.label;
}
