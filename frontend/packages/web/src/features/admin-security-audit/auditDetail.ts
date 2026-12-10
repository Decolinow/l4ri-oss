import { humanize } from '../../utils/labels';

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
  value.length > 24 && /^(?:[a-z]{1,8}_)?[0-9a-f]{16,}$|^[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i.test(value);

const scalarText = (value: unknown): string | undefined => {
  if (value === null || value === undefined || value === '') return undefined;
  if (typeof value === 'boolean') return value ? 'Yes' : 'No';
  if (typeof value === 'string' || typeof value === 'number') return String(value);
  return undefined;
};

/** A nested value reads as a short list or a count, never as JSON. */
const nestedText = (value: unknown): string | undefined => {
  if (Array.isArray(value)) {
    if (value.length === 0) return undefined;
    const scalars = value.map(scalarText);
    return scalars.every((item) => item !== undefined) ? scalars.join(', ') : `${value.length} items`;
  }
  if (value && typeof value === 'object') {
    const keys = Object.keys(value as object);
    return keys.length === 0 ? undefined : `${keys.length} ${keys.length === 1 ? 'field' : 'fields'}`;
  }
  return scalarText(value);
};

/**
 * Turns the stored detail of an audit event into something a person reads. Free text (the usual case) stays as it is. A payload that
 * is JSON becomes label and value rows with readable labels (`tenantId` is "Tenant ID"); the raw text goes to the technical details.
 */
export function describeAuditDetail(detail: string | null | undefined): AuditDetailView {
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
  const entries: [string, unknown][] = Array.isArray(parsed) ? [['Items', parsed]] : Object.entries(parsed as Record<string, unknown>);
  const fields = entries
    .map(([key, value]): AuditDetailField | undefined => {
      const shown = nestedText(value);
      return shown === undefined ? undefined : { label: humanize(key), value: shown };
    })
    .filter((field): field is AuditDetailField => field !== undefined);
  return fields.length === 0 ? { kind: 'text', text: 'No details recorded.' } : { kind: 'fields', fields, raw };
}
