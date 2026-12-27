import type { AdminAgentResponseSchema } from '../../types';
import { t } from '../../i18n';

/** Limits enforced by the server (`AgentResponseSchema.Validate`); the editor checks them first so the user sees the problem inline. */
export const MAX_RESPONSE_SCHEMA_NAME_LENGTH = 64;
export const MAX_RESPONSE_SCHEMA_CHARACTERS = 64 * 1024;

/** The response schema part of the agent editor. `schemaText` is the raw JSON the user typed. */
export interface ResponseSchemaDraft {
  enabled: boolean;
  name: string;
  schemaText: string;
  strict: boolean;
}

export interface ResponseSchemaProblem {
  field: 'name' | 'schema';
  message: string;
}

export interface ResponseSchemaRequestFields {
  responseSchema?: AdminAgentResponseSchema;
  clearResponseSchema?: true;
}

export function responseSchemaToDraft(stored: AdminAgentResponseSchema | null | undefined): ResponseSchemaDraft {
  return stored
    ? { enabled: true, name: stored.name, schemaText: JSON.stringify(stored.schema, null, 2), strict: stored.strict }
    : { enabled: false, name: '', schemaText: '', strict: true };
}

/** The first problem with an enabled draft, or null. A disabled draft has none. The server repeats every check. */
export function validateResponseSchemaDraft(draft: ResponseSchemaDraft | undefined): ResponseSchemaProblem | null {
  if (!draft?.enabled) return null;
  const name = draft.name.trim();
  if (!name) return { field: 'name', message: t('Enter a name for the schema.') };
  if (name.length > MAX_RESPONSE_SCHEMA_NAME_LENGTH || !/^[A-Za-z0-9_-]+$/.test(name)) {
    return {
      field: 'name',
      message: t('Use letters, digits, "_" and "-" only, up to {max} characters.', { max: MAX_RESPONSE_SCHEMA_NAME_LENGTH }),
    };
  }
  const text = draft.schemaText.trim();
  if (!text) return { field: 'schema', message: t('Paste the JSON Schema document.') };
  let parsed: unknown;
  try {
    parsed = JSON.parse(text);
  } catch (error) {
    const reason = error instanceof Error ? error.message : t('it cannot be parsed');
    return { field: 'schema', message: t('The schema is not valid JSON: {reason}', { reason }) };
  }
  if (parsed === null || typeof parsed !== 'object' || Array.isArray(parsed)) {
    return { field: 'schema', message: t('The schema must be a JSON object, for example { "type": "object", ... }.') };
  }
  if (JSON.stringify(parsed).length > MAX_RESPONSE_SCHEMA_CHARACTERS) {
    return { field: 'schema', message: t('The schema is larger than {max} KiB.', { max: MAX_RESPONSE_SCHEMA_CHARACTERS / 1024 }) };
  }
  return null;
}

/**
 * The request members for a save. Nothing is sent while the section was never opened (the server keeps the stored
 * schema), for a CLI agent (the API refuses a schema there and clears a stored one itself when the kind changes), or
 * when the draft equals what is stored. Switching the schema off sends `clearResponseSchema`.
 */
export function buildResponseSchemaFields(
  draft: ResponseSchemaDraft | undefined,
  stored: AdminAgentResponseSchema | null | undefined,
  isCliAgent: boolean,
): ResponseSchemaRequestFields {
  if (!draft || isCliAgent) return {};
  if (!draft.enabled) return stored ? { clearResponseSchema: true } : {};
  if (validateResponseSchemaDraft(draft)) return {};
  const schema = JSON.parse(draft.schemaText.trim()) as Record<string, unknown>;
  const next: AdminAgentResponseSchema = { name: draft.name.trim(), schema, strict: draft.strict };
  const unchanged = stored
    && stored.name === next.name
    && stored.strict === next.strict
    && JSON.stringify(stored.schema) === JSON.stringify(next.schema);
  return unchanged ? {} : { responseSchema: next };
}
