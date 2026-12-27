import { humanize } from '../../utils/labels';
import { shortenId } from '../../design-system/components/LariIdCell';
import { toolDisplay } from '../../utils/toolName';
import { toolRiskLabel } from '../../utils/labels';
import { formatDisplayDate } from '../../utils/formatting';
import { permissionLabel } from '../admin/accessControl';
import { getLanguage, msg, t, tn } from '../../i18n';

/** One row of a readable detail: a label and the value, both plain text. */
export interface AuditDetailField {
  label: string;
  value: string;
}

/** What the Detail column shows: a sentence as it is, or the fields of a structured payload with the raw text kept apart. */
export type AuditDetailView =
  | { kind: 'empty' }
  | { kind: 'text'; text: string }
  | { kind: 'fields'; fields: AuditDetailField[]; raw: string };

/** The most rows a cell shows; the raw payload under "Technical details" holds the rest. */
export const AUDIT_DETAIL_MAX_FIELDS = 4;

/** An opaque identifier (`ch_01a2...`, a GUID, a long hex run). Words and dotted permission names are not ids and keep wrapping. */
export const isMachineId = (value: string): boolean =>
  value.length > 24 && (/^(?:[a-z]{1,8}_)?[0-9a-f]{16,}$|^[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i.test(value) || OPAQUE_PREFIXED_ID.test(value));

/** A provider call id (`toolu_01Fw...`, `call_...`): a short lowercase prefix, an underscore and a long run of letters and digits with a digit in it. */
const OPAQUE_PREFIXED_ID = /^[a-z]{2,8}_(?=[A-Za-z0-9]*\d)[A-Za-z0-9]{16,}$/;

/** The ids inside a sentence ("approved toolu_01Fw... of run 3f2c9a1e-..."): the same shapes as `isMachineId`, found anywhere in the text. */
const ID_IN_TEXT = /\b(?:[a-z]{1,8}_)?[0-9a-f]{20,}\b|\b[a-z]{2,8}_(?=[A-Za-z0-9]*\d)[A-Za-z0-9]{16,}\b|\b[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}\b/gi;

/**
 * The sentence with each opaque id cut in the middle (`toolu_01Fw4gAbCd…xYz123`), so a tool-call id or a run id does not run through
 * the Detail column. The caller keeps the whole text for the tooltip, where the full id can be read and copied.
 */
export function shortenIdsInText(text: string): string {
  return text.replace(ID_IN_TEXT, (id) => shortenId(id));
}

/** A tool's technical name (`dcs_create_production`) as words; a registered API or MCP tool keeps the name it was given. */
function toolWords(name: string): string {
  const shown = toolDisplay(name);
  if (shown.isFriendly) return shown.label;
  return t(codeAsWords(name));
}

function codeAsWords(name: string): string {
  const words = name.replace(/_+/g, ' ');
  return words.charAt(0).toUpperCase() + words.slice(1);
}

/** Sentences the server stores in its own technical words, as a person says them. */
const STORED_SENTENCES: Record<string, string> = {
  'MFA challenge verified.': msg('Second-step code accepted.'),
  'MFA enrollment started.': msg('Two-step verification setup started.'),
  'MFA enrollment confirmed.': msg('Two-step verification turned on.'),
  'MFA disabled.': msg('Two-step verification turned off.'),
  'MFA device replacement started.': msg('Change of authenticator device started.'),
  'Invalid TOTP/recovery code.': msg('Wrong authenticator or recovery code.'),
};

/** Event codes a module records about its own jobs. */
const EVENT_CODES: Record<string, string> = {
  request_refused: msg('Media request refused'),
  job_admitted: msg('Media request accepted'),
  job_succeeded: msg('Media request finished'),
  job_failed: msg('Media request failed'),
  job_canceled: msg('Media request canceled'),
  job_cancel_requested: msg('Cancelling a media request'),
  output_deleted: msg('Generated file deleted'),
};

const BACKGROUND_SENTENCES: Record<string, string> = {
  approved: msg('Background action approved.'),
  denied: msg('Background action denied.'),
  cancelled: msg('Background action cancelled.'),
  expired: msg('Background action expired without a decision.'),
  succeeded: msg('Background action succeeded.'),
  failed: msg('Background action failed.'),
};

/**
 * The sentence as a person reads it: the run and call ids the host puts in front of an approval or a background action are left
 * out, and a tool is named in words. The cell keeps the stored text in its tooltip, so nothing is lost.
 */
export function plainAuditSentence(text: string): string {
  if (Object.hasOwn(STORED_SENTENCES, text)) return t(STORED_SENTENCES[text]);
  // The reason a person typed follows " Reason: " and is shown as written.
  const approval = /^Run [0-9a-f-]{32,36}: tool call \S+ (approved|rejected)\.(?: Tool: (\S+) Risk: (\w+)\.)?(?: Reason: (.*))?$/is.exec(text);
  if (approval) {
    const [, verb, tool, risk, reason] = approval;
    return [
      verb.toLowerCase() === 'approved' ? t('Tool call approved.') : t('Tool call rejected.'),
      tool ? `${t('Tool')}: ${toolWords(tool)}. ${t('Risk: {level}', { level: t(toolRiskLabel(risk)).toLowerCase() })}.` : '',
      reason ? `${t('Reason')}: ${reason}` : '',
    ].filter(Boolean).join(' ');
  }
  const renamed = /^Display name changed from '([\s\S]*)' to '([\s\S]*)'\.$/.exec(text);
  if (renamed) return t('Display name changed from \'{from}\' to \'{to}\'.', { from: renamed[1], to: renamed[2] });
  const background = /^Background action [0-9a-f-]{32,36}: tool (\S+) (approved|denied|cancelled|expired|succeeded|failed)\.(?: Reason: (.*))?$/is.exec(text);
  if (background) {
    const [, tool, verb, reason] = background;
    return [
      t(BACKGROUND_SENTENCES[verb.toLowerCase()]),
      `${t('Tool')}: ${toolWords(tool)}.`,
      reason ? `${t('Reason')}: ${reason}` : '',
    ].filter(Boolean).join(' ');
  }
  return text
    .replace(/^Background action [0-9a-f-]{32,36}: tool (\S+)/i, (_, name: string) => `Background action: ${toolWords(name)}`)
    .replace(/ in run [0-9a-f-]{32,36}\b/gi, '')
    .replace(/\b([Tt]ool):? ([a-z][a-z0-9]*(?:_[a-z0-9]+)+)\b/g, (_, word: string, name: string) => `${word}: ${toolWords(name)}`);
}

const scalarText = (value: unknown): string | undefined => {
  if (value === null || value === undefined || value === '') return undefined;
  if (typeof value === 'boolean') return value ? t('Yes') : t('No');
  if (typeof value === 'string' || typeof value === 'number') return String(value);
  return undefined;
};

/** A nested value reads as a short list or a count, never as JSON. */
const nestedText = (value: unknown): string | undefined => {
  if (Array.isArray(value)) {
    if (value.length === 0) return undefined;
    const scalars = value.map(scalarText);
    return scalars.every((item) => item !== undefined) ? scalars.join(', ') : tn(value.length, '{count} item', '{count} items');
  }
  if (value && typeof value === 'object') {
    const keys = Object.keys(value as object);
    return keys.length === 0 ? undefined : tn(keys.length, '{count} field', '{count} fields');
  }
  return scalarText(value);
};

/** The subject of a generic module mirror: `Controller.Action key=value`, code that says nothing to the person reading. */
const isCodeSubject = (value: unknown): boolean =>
  typeof value === 'string' && /^[A-Z][A-Za-z]+\.[A-Z][A-Za-z]+( [A-Za-z]+=\S*)*$/.test(value.trim());

/** A module mirror's subject made of a tool name and, at times, the id of the record ("financial_register_document 01a2..."). */
const TOOL_SUBJECT = /^([a-z][a-z0-9]*(?:_[a-z0-9]+)+)(?: (?:[0-9a-f-]{32,36}|[a-z]{1,8}_[0-9a-f]{16,}))?$/;

/** A tool subject as words, without the record id (the raw payload keeps it); any other subject as written. */
const subjectWords = (value: string): string => {
  const tool = TOOL_SUBJECT.exec(value.trim());
  if (!tool) return value;
  return Object.hasOwn(EVENT_CODES, tool[1]) ? t(EVENT_CODES[tool[1]]) : toolWords(tool[1]);
};

/** The ids of the profiles a person held: a custom profile's id ("apf_...") says nothing, a built-in one reads as a word. */
const profileNames = (ids: unknown[]): string =>
  ids.map((id) => String(id).startsWith('apf_') ? t('Custom profile') : t(humanize(String(id)))).join(', ');

/** Payload keys the product writes, so the catalogue has their labels. */
export const AUDIT_FIELD_LABELS: readonly string[] = [msg('Revoked by'), msg('Expires at')];

const ISO_INSTANT = /^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}(:\d{2}(\.\d+)?)?(Z|[+-]\d{2}:\d{2})?$/;

/** Fields whose value is a code of the product (a module, a decision): shown translated when the catalog knows the word. */
const CODE_VALUE_KEYS = new Set(['module', 'starterOf', 'decision', 'entityType', 'status']);

const codeWord = (value: string): string => {
  const words = humanize(value);
  const translated = t(words);
  return translated === words ? value : translated;
};

/** The sentences a module sends when it has none of its own for what it did. */
const GENERIC_LABELS = new Set(['Module action recorded', 'Module action failed']);

/** True when the reader's language has no words for a stored English text. A text with accents is not English. */
const untranslated = (text: string) => getLanguage() !== 'en-US' && t(text) === text && !/[\u00C0-\u00FF]/.test(text);

/** A module's sentence in the reader's language; one without a translation never reaches the row as written. */
const moduleSentence = (label: string) => (untranslated(label) ? t('System action') : t(label));

/**
 * Turns the stored detail of an audit event into something a person reads. Free text (the usual case) stays as it is. A payload that
 * is JSON becomes label and value rows with readable labels (`tenantId` is "Organization ID"); the raw text goes to the technical details.
 */
export function describeAuditDetail(detail: string | null | undefined, permissionName?: (id: string) => string | undefined): AuditDetailView {
  const text = (detail ?? '').trim();
  if (!text) return { kind: 'empty' };
  if (!(text.startsWith('{') || text.startsWith('['))) return { kind: 'text', text };
  let parsed: unknown;
  try {
    parsed = JSON.parse(text);
  } catch {
    return { kind: 'text', text };
  }
  if (parsed === null || typeof parsed !== 'object') return { kind: 'text', text };
  const raw = JSON.stringify(parsed, null, 2);
  const entries: [string, unknown][] = Array.isArray(parsed) ? [[t('Items'), parsed]] : Object.entries(parsed as Record<string, unknown>);
  const object = Array.isArray(parsed) ? {} : parsed as Record<string, unknown>;
  const code = isCodeSubject(object.actionSubject);
  // With a sentence for the action, its technical name only repeats it in code: it stays in the raw payload.
  const sentence = typeof object.actionLabel === 'string' && object.actionLabel.trim() !== '';
  const starter = typeof object.starterOf === 'string';
  // A module call recorded by a dotted action code: that code and the permission's say nothing to a person.
  const dotted = typeof object.action === 'string' && /^[a-z][\w-]*(\.[\w-]+)+$/.test(object.action);
  const fields = entries
    .filter(([key]) => !((code && key === 'actionSubject') || ((code || sentence) && key === 'action') || (dotted && (key === 'action' || key === 'permission'))))
    .map(([key, value]): AuditDetailField | undefined => {
      const shown = nestedText(value);
      if (shown === undefined) return undefined;
      if (/profileIds$/i.test(key) && Array.isArray(value)) return { label: t('Profiles'), value: profileNames(value) };
      if (key === 'actionSubject') return { label: t(humanize(key)), value: shortenIdsInText(subjectWords(shown)) };
      // A module writes its action sentence in English; the console's translation of it is shown.
      if (key === 'actionLabel') return { label: t('Action'), value: moduleSentence(shown) };
      // The product's permission ids read as the access screens name them (a module's own id stays as written), and a stored
      // instant as a date.
      if (/^permissions?$/i.test(key)) return { label: t(humanize(key)), value: shown.split(/[,\s]+/).filter(Boolean).map((id) => (id.startsWith('lari.') ? permissionLabel(id) : permissionName?.(id) ?? id)).join(', ') };
      if (ISO_INSTANT.test(shown)) return { label: t(humanize(key)), value: formatDisplayDate(shown) };
      // The name of a profile the product ships is translated; a name a person typed never is.
      // A module's outcome is a code: one the language has no words for stays in the raw payload.
      if (key === 'result' && sentence && /^[a-z]+(_[a-z]+)*$/.test(shown) && untranslated(humanize(shown))) return undefined;
      if (key === 'result' && sentence) return { label: t(humanize(key)), value: codeWord(shown) };
      const text = CODE_VALUE_KEYS.has(key) ? codeWord(shown) : starter && key === 'name' ? t(shown) : shown;
      return { label: key === 'tenantId' ? t('Organization ID') : t(humanize(key)), value: isMachineId(text) ? text : shortenIdsInText(text) };
    })
    .filter((field): field is AuditDetailField => field !== undefined);
  return fields.length === 0 ? { kind: 'text', text: t('No details recorded.') } : { kind: 'fields', fields, raw };
}

/** The Event column of the session endings, known by the sentence the server stores as their detail. */
const SESSION_END_EVENTS: Record<string, string> = {
  'Signed out; this session was ended.': msg('Signed out'),
  'Signed out everywhere; every session was ended.': msg('Signed out everywhere'),
  'Two-step verification changed; the other sessions were revoked.': msg('Other sessions ended'),
};

/**
 * The sentence a module sends for its own action, so the Event column does not say "Module call succeeded": a JSON detail with
 * `actionLabel` ("Approved a site article") and, optionally, `actionSubject` (the title of what was acted on).
 */
export function auditActionSentence(detail: string | null | undefined): string | undefined {
  const text = (detail ?? '').trim();
  if (Object.hasOwn(SESSION_END_EVENTS, text)) return t(SESSION_END_EVENTS[text]);
  if (!text.startsWith('{')) return undefined;
  try {
    const { actionLabel, actionSubject } = JSON.parse(text) as { actionLabel?: unknown; actionSubject?: unknown };
    if (typeof actionLabel !== 'string' || !actionLabel.trim()) return undefined;
    const written = actionLabel.trim();
    const label = moduleSentence(written);
    const subject = typeof actionSubject === 'string' && !isCodeSubject(actionSubject) && !isMachineId(actionSubject.trim()) ? actionSubject.trim() : '';
    if (!subject) return label;
    const words = subjectWords(subject);
    // A tool or event code the language has no words for says nothing: the raw payload keeps it.
    const code = TOOL_SUBJECT.exec(subject)?.[1];
    const known = !code || Object.hasOwn(EVENT_CODES, code) || toolDisplay(code).isFriendly || !untranslated(codeAsWords(code));
    if (GENERIC_LABELS.has(written)) {
      if (!known || !TOOL_SUBJECT.test(subject)) return t('System action');
      return written === 'Module action failed' ? t('Failed: {action}', { action: words }) : words;
    }
    return known ? `${label}: ${words}` : label;
  } catch {
    return undefined;
  }
}
