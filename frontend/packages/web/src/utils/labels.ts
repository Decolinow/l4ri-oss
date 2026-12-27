import { msg, t } from '../i18n';
export type LariStatusTone = 'success' | 'info' | 'warning' | 'error' | 'neutral';

/** Words that stay upper case wherever they appear in a humanized identifier. */
const ACRONYMS = new Set([
  'ai', 'api', 'cpu', 'csv', 'dns', 'id', 'ip', 'json', 'jwt', 'llm', 'mcp', 'mfa', 'ocr', 'oidc',
  'ok', 'pdf', 'rag', 'saml', 'sdk', 'sms', 'sql', 'sso', 'tls', 'totp', 'ttl', 'ui', 'uri', 'url',
  'utc', 'uuid',
]);

const GUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
/** Letters first; words are joined by `_` or `-`. Spaces, dots, digits first and other characters are not identifiers. */
const IDENTIFIER = /^\p{L}[\p{L}\p{N}]*(?:[_-][\p{L}\p{N}]+)*$/u;

function splitWords(value: string): string[] {
  return value
    .replace(/(\p{Ll}|\p{N})(\p{Lu})/gu, '$1 $2')
    .replace(/(\p{Lu})(\p{Lu}\p{Ll})/gu, '$1 $2')
    .split(/[_\-\s]+/u)
    .filter(Boolean);
}

/**
 * Turns an enum or identifier (`NotDiscovered`, `pending_approval`, `disabled-by-error`) into
 * sentence-case text (`Not discovered`). Acronyms stay upper case, and a GUID, a number, a URL or
 * any text that is not an identifier is returned unchanged. Independent of the runtime locale.
 */
export function humanize(value: string): string {
  if (typeof value !== 'string') return '';
  if (GUID.test(value) || !IDENTIFIER.test(value)) return value;
  // A single all-caps token (`UTC`, `SQL`) is already as readable as it gets.
  if (!/[_-]/u.test(value) && value === value.toUpperCase() && value !== value.toLowerCase()) return value;
  const mixedCase = value !== value.toUpperCase();
  const words = splitWords(value).map((word, index) => {
    const lower = word.toLowerCase();
    if (ACRONYMS.has(lower)) return word.toUpperCase();
    // An upper-case run inside a mixed-case identifier is an acronym (`SqlRAG`); in CONSTANT_CASE it is just shouting.
    if (mixedCase && word.length > 1 && word === word.toUpperCase()) return word;
    return index === 0 ? lower.charAt(0).toUpperCase() + lower.slice(1) : lower;
  });
  return words.join(' ');
}

const RAW_USER_ID = /^(?:[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}|[0-9a-f]{24,})$/i;

/** An actor stored on a record (`updatedBy`) for a person to read: the value itself, or '' when it is only a raw user id (GUID or long hex). */
export function readableActor(value: string | null | undefined): string {
  const text = value?.trim() ?? '';
  return RAW_USER_ID.test(text) ? '' : text;
}

const TONE_BY_KEY:Record<string, LariStatusTone> = {
  enabled: 'success', active: 'success', ok: 'success', completed: 'success', complete: 'success',
  success: 'success', succeeded: 'success', healthy: 'success', ready: 'success', approved: 'success',
  connected: 'success', online: 'success', published: 'success', fresh: 'success',
  running: 'info', started: 'info', processing: 'info', pending: 'info', queued: 'info',
  executing: 'info', streaming: 'info', inprogress: 'info', working: 'info', syncing: 'info',
  warning: 'warning', degraded: 'warning', paused: 'warning', stale: 'warning',
  pendingapproval: 'warning', awaitingapproval: 'warning',
  failed: 'error', failure: 'error', error: 'error', errored: 'error', disabledbyerror: 'error',
  blocked: 'error', rejected: 'error', denied: 'error', unhealthy: 'error', breached: 'error',
};

/**
 * Maps a status value to a tone by its normalised key (case, spaces, `_` and `-` ignored).
 * Unknown values are neutral. Domain values that need another tone are passed to
 * `LariStatusTag` through its `toneMap`.
 */
export function statusTone(value: string): LariStatusTone {
  if (typeof value !== 'string') return 'neutral';
  const key = value.toLowerCase().replace(/[^\p{L}\p{N}]/gu, '');
  const exact = TONE_BY_KEY[key];
  if (exact) return exact;
  if (key.startsWith('needs') || key.startsWith('awaiting')) return 'warning';
  return 'neutral';
}

/**
 * How a tool's risk level reads in a form or a table: the same words everywhere, never the enum (`ReadOnly`).
 * Keys are the values the API stores; a value that is not listed falls back to `humanize`.
 */
export const TOOL_RISK_LABELS: Readonly<Record<string, string>> = {
  ReadOnly: msg('Read only'),
  Write: msg('Writes data'),
  Destructive: msg('Destructive'),
  Privileged: msg('Privileged'),
};

/** A longer line for a select option: what the level means. */
export const TOOL_RISK_DESCRIPTIONS: Readonly<Record<string, string>> = {
  ReadOnly: msg('Read only (safe, changes nothing)'),
  Write: msg('Writes data (has side effects)'),
  Destructive: msg('Destructive (deletes or cannot be undone)'),
  Privileged: msg('Privileged (administrative or sensitive)'),
};

export function toolRiskLabel(risk: string | null | undefined): string {
  if (!risk) return t('Unknown');
  return t(TOOL_RISK_LABELS[risk] ?? humanize(risk));
}

export function toolRiskDescription(risk: string): string {
  return t(TOOL_RISK_DESCRIPTIONS[risk] ?? humanize(risk));
}
