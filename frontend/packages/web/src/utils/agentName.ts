import { t, msg } from '../i18n';

/** The words for the host's default agent; its stored name is an identifier. */
const DEFAULT_AGENT = 'DefaultAgent';
const ASSISTANT = msg('Assistant');

const registered = new Map<string, string>();

/**
 * Gives agents a readable name: keys are stored agent names, values are texts to show (mark them with `msg` and register
 * their translations). The stored name stays the identifier everywhere else.
 */
export function registerAgentNames(names: Readonly<Record<string, string>>): void {
  Object.entries(names).forEach(([name, label]) => registered.set(name, label));
}

/** An agent's name as a person reads it; a name nobody registered is shown as written. */
export function agentDisplayName(name: string | null | undefined): string {
  if (!name) return '';
  if (name === DEFAULT_AGENT) return t(ASSISTANT);
  const label = registered.get(name);
  return label ? t(label) : name;
}
