import { msg, t } from '../../i18n';

/** What the server writes in place of the text of an erased entry (`MemoryAuditEntry.DeletedDetail` and `RedactedSearchDetail`). */
export const ERASED_WRITE_DETAIL = '[deleted]';
export const ERASED_SEARCH_DETAIL = '[redacted]';

export const ERASED_WRITE_LABEL = msg('Memory deleted; its text was erased');
export const ERASED_SEARCH_LABEL = msg('Search text erased');

/**
 * The Detail cell of a memory audit entry. A deleted memory's write entry already carries the placeholder `[deleted]` as its detail, and
 * `deletedAt` is set on the same entry, so appending " (deleted)" to the detail said it twice ("[deleted] (deleted)"). The placeholder is
 * replaced by one clear sentence; a deleted entry that still has a readable detail keeps it and gets the suffix once.
 */
export function describeMemoryAuditDetail(entry: { detail?: string | null; deletedAt?: string | null }): string {
  const detail = (entry.detail ?? '').trim();
  if (detail === ERASED_WRITE_DETAIL) return t(ERASED_WRITE_LABEL);
  if (detail === ERASED_SEARCH_DETAIL) return t(ERASED_SEARCH_LABEL);
  if (!detail) return entry.deletedAt ? t(ERASED_WRITE_LABEL) : '';
  return entry.deletedAt ? t('{detail} (memory deleted)', { detail }) : detail;
}
