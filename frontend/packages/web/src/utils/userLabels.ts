import { getLanguage, msg, t } from '../i18n';
/** Events recorded before this day carry no copy of the actor's name. */
export const NAMES_RECORDED_SINCE = new Date(2026, 11, 26);

/** What a screen says when nothing records who acted; `at` is when it happened, so an old event says why. */
export function noRecordOfWho(at?: string | null): string {
  return at && new Date(at) < NAMES_RECORDED_SINCE
    ? t('No record of who it was (before {date})', { date: NAMES_RECORDED_SINCE.toLocaleDateString(getLanguage()) })
    : t('No record of who it was');
}

/** The few user fields a label needs; a full access profile satisfies it. */
export interface UserLabelSource {
  userId: string;
  displayName?: string | null;
  userName?: string | null;
}

/** What a screen prints for a person: the `text` as the main content, and a `hint` for a tooltip when the text alone is not the whole story. */
export interface UserLabel {
  text: string;
  /** Shown in a tooltip: the short id of a user that cannot be named. */
  hint?: string;
  /** False when the person could not be named (deleted account, or a list that is not available to the viewer). */
  known: boolean;
}

/** The label of a user that cannot be named. */
export const UNKNOWN_USER = msg('Unknown user');

const RAW_USER_ID = /^(?:[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}|[0-9a-f]{24,})$/i;

/** The first characters of an id: enough to tell two unknown things apart, never a whole guid. */
export const shortId = (id: string): string => (id.length <= 8 ? id : id.slice(0, 8));

/** True for a value that is only a raw user id (a GUID or a long hex id): never fit to be the main text of a screen. */
export const isRawUserId = (value: string | null | undefined): boolean => RAW_USER_ID.test(value?.trim() ?? '');

/**
 * The one rule for printing the person behind a stored user id (`updatedBy`, `userId`, `decidedBy`), for every screen:
 * - the name the server already resolved (`knownName`) wins;
 * - else the display name, or the user name, of the matching user in `users`;
 * - else a raw id (a deleted account, or a viewer that may not read the user list) is "Unknown user" with the short id as the hint;
 * - else the value itself, because it is already readable (`system`, a login name, an e-mail).
 * An empty id returns an empty text, so the caller can leave the whole phrase out.
 */
export function describeUser(
  userId: string | null | undefined,
  users?: readonly UserLabelSource[] | null,
  knownName?: string | null,
): UserLabel {
  const id = userId?.trim() ?? '';
  const name = knownName?.trim();
  if (name) return { text: name, known: true };
  if (!id) return { text: '', known: false };
  const user = users?.find((candidate) => candidate.userId === id);
  const label = user?.displayName?.trim() || user?.userName?.trim();
  if (label) return { text: label, known: true };
  if (isRawUserId(id)) return { text: t(UNKNOWN_USER), hint: t('User {id}', { id: shortId(id) }), known: false };
  return { text: id, known: true };
}

/** The text of {@link describeUser}, for a place that takes a string (a sort key, an aria-label, a sentence). */
export const userLabelText = (
  userId: string | null | undefined,
  users?: readonly UserLabelSource[] | null,
  knownName?: string | null,
): string => describeUser(userId, users, knownName).text;
