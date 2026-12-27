import { t } from '../i18n';
/**
 * Returns a message when the text is not a JSON object, or null when it is valid. Empty text is valid: it means
 * "no value". Used by the fields that take a JSON object typed by hand, so a mistake shows before saving.
 */
export function jsonObjectError(text: string, label: string): string | null {
  const trimmed = text.trim();
  if (!trimmed) return null;
  let parsed: unknown;
  try {
    parsed = JSON.parse(trimmed);
  } catch {
    return t('{label} must be valid JSON.', { label });
  }
  return parsed !== null && typeof parsed === 'object' && !Array.isArray(parsed)
    ? null
    : t('{label} must be a JSON object.', { label });
}
