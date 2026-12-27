import { t, msg } from '../../i18n';
import { translateLabel } from './argumentLabels';
/**
 * The full arguments of a tool call an agent paused on, as the runtime sends them next to the one-line summary: the arguments as a
 * JSON object (a sensitive value replaced by `***`), whether any value was cut to fit, and where. The same fields travel on a pending
 * approval, on a background action waiting for approval and on the approval-requested run event, where `arguments` may also be null
 * (a tool that does not share them, or an older runtime): the summary line is then the fallback. Nothing here recovers a hidden value.
 */

/** What the runtime writes where it hides a sensitive value, and what it ends a value with where it cut it short. */
export const HIDDEN_VALUE = '***';
export const TRUNCATION_MARK = '…[truncated]';
/** The words a person reads where a value is hidden. */
export const HIDDEN_TEXT = msg('Hidden for safety');

export interface ToolArguments {
  /** The arguments by name; null or absent when the tool does not share them (the summary line is then the fallback). */
  arguments?: Record<string, unknown> | null;
  /** True when at least one value was cut to fit. */
  argumentsTruncated?: boolean;
  /** Paths of the cut values (`sections[2].instruction`); each of those values ends with the truncation mark. */
  argumentsTruncatedFields?: string[] | null;
}

export interface ReadToolArguments {
  /** The arguments as an object, or null when there are none to show. */
  values: Record<string, unknown> | null;
  truncated: boolean;
  /** The cut paths as the runtime wrote them. */
  cutPaths: string[];
}

export const isPlainObject = (value: unknown): value is Record<string, unknown> =>
  typeof value === 'object' && value !== null && !Array.isArray(value);

/** Reads the fields from a pending approval, a background action or an event's data; anything of another shape counts as absent. */
export function readToolArguments(source: unknown): ReadToolArguments {
  const record = isPlainObject(source) ? source : {};
  const values = isPlainObject(record.arguments) ? record.arguments : parseArgumentsObject(record.arguments);
  const cutPaths = Array.isArray(record.argumentsTruncatedFields)
    ? record.argumentsTruncatedFields.filter((path): path is string => typeof path === 'string' && path.trim() !== '').map((path) => path.trim())
    : [];
  return { values, truncated: record.argumentsTruncated === true || cutPaths.length > 0, cutPaths };
}

/** The arguments of a call kept as JSON text (the chat keeps them that way), or null when the text is not an object. */
export function parseArgumentsObject(value: unknown): Record<string, unknown> | null {
  if (typeof value !== 'string') return null;
  const text = value.trim();
  if (!text.startsWith('{')) return null;
  try {
    const parsed: unknown = JSON.parse(text);
    return isPlainObject(parsed) ? parsed : null;
  } catch {
    return null;
  }
}

/** The list or object a text holds as whole JSON; null for any other text, a cut one included. */
export function parseStructuredText(text: string): Record<string, unknown> | unknown[] | null {
  const trimmed = text.trim();
  if (!/^[[{]/.test(trimmed)) return null;
  try {
    const parsed: unknown = JSON.parse(trimmed);
    return Array.isArray(parsed) || isPlainObject(parsed) ? parsed : null;
  } catch {
    return null;
  }
}

/** `visualSpecJson` and `required_disclosures_json` into "Visual spec" and "Required disclosures": sentence case, no format suffix. */
export function humanizeLabel(key: string): string {
  const bare = key.trim().replace(/[_\s-]*json$/i, '') || key.trim();
  const words = bare.replace(/([a-z0-9])([A-Z])/g, '$1 $2').replace(/[_-]+/g, ' ').replace(/\s+/g, ' ').trim().toLowerCase();
  return words ? translateLabel(words.charAt(0).toUpperCase() + words.slice(1)) : key;
}

/** A cut path in words: `sections[2].instruction` reads "Sections › item 3 › Instruction". */
export function describeCutPath(path: string): string {
  const parts: string[] = [];
  for (const match of Array.from(path.matchAll(/([^.[\]]+)|\[(\d+)\]/g))) {
    if (match[2] !== undefined) parts.push(t('item {number}', { number: Number(match[2]) + 1 }));
    else parts.push(humanizeLabel(match[1]));
  }
  return parts.join(' › ');
}

/** True for a value the runtime hid: the whole value is the hidden mark. */
export const isHidden = (value: unknown): boolean => value === HIDDEN_VALUE;

/** True when a value (text or nested) carries the mark of a cut. */
export function isCut(value: unknown): boolean {
  if (typeof value === 'string') return value.includes(TRUNCATION_MARK);
  if (Array.isArray(value)) return value.some(isCut);
  if (isPlainObject(value)) return Object.values(value).some(isCut);
  return false;
}
