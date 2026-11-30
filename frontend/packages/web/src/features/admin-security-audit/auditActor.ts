import { describeUser, isRawUserId, shortId, type UserLabelSource } from '../../utils/userLabels';
import type { SecurityAuditEntry } from '../../types';

/** Who did it, as the Actor column prints it. */
export interface AuditActorLabel {
  /** Always readable, never a whole guid. */
  text: string;
  /** Tooltip: the login name behind a resolved name, or the short id of a user that cannot be named. */
  tooltip?: string;
  /** The full raw id a copy button puts on the clipboard; only set when the text stands in for an id. */
  copyValue?: string;
  /** True when the text names a person or a login, false for "Unknown user" and "System". */
  readable: boolean;
}

/**
 * For these events the identifier is what the event is about (a tenant, a tool call, a price override), not the person who acted, so
 * it never becomes the Actor; the acting user is `userId`.
 */
const SUBJECT_ACTIONS = /^(Tenant|PricingOverride|ToolApproval|BackgroundAction)/;

export const SYSTEM_ACTOR = 'System';
export const UNKNOWN_ACTOR = 'Unknown';

/** Events a person causes by signing in; without a user or a login they are "Unknown", never "System". */
const SIGN_IN_ACTIONS = /^(Login|Mfa|AccountLockedOut|PasswordChange)/;

/**
 * The Actor of an audit event: the person who did it. A user the tenant list can name wins; for a sign-in the identifier is the login
 * name, which is readable as it is; a bare user id that cannot be named is "Unknown user" with its short id; an event with neither
 * was made by the system. The subject of the event (the tool, the tenant mode) is not here: the Detail column says it once.
 */
export function describeAuditActor(
  entry: Pick<SecurityAuditEntry, 'action' | 'identifier' | 'userId'>,
  users?: readonly UserLabelSource[] | null,
): AuditActorLabel {
  const userId = entry.userId?.trim() ?? '';
  // A client that sent a missing login as JavaScript `undefined`/`null` leaves that word in the trail: it is no identifier.
  const rawIdentifier = (entry.identifier ?? '').trim();
  const identifier = /^(undefined|null)$/i.test(rawIdentifier) ? '' : rawIdentifier;
  const isSubjectEvent = SUBJECT_ACTIONS.test(entry.action);

  const listed = userId ? users?.find((user) => user.userId === userId) : undefined;
  if (listed) {
    const label = describeUser(userId, users);
    const login = identifier && identifier !== label.text && !isSubjectEvent ? `Login ${identifier}` : undefined;
    return { text: label.text, tooltip: login, readable: true };
  }

  const identifierIsActor = identifier !== '' && !isSubjectEvent && !isRawUserId(identifier) && identifier.length <= 40;
  if (identifierIsActor) return { text: identifier, readable: true };

  if (userId) {
    const label = describeUser(userId, users);
    return label.known
      ? { text: label.text, readable: true }
      : { text: label.text, tooltip: label.hint ?? `User ${shortId(userId)}`, copyValue: userId, readable: false };
  }

  // A sign-in that names nobody was made by somebody we cannot identify, not by the system.
  if (SIGN_IN_ACTIONS.test(entry.action)) return { text: UNKNOWN_ACTOR, readable: false };
  return { text: SYSTEM_ACTOR, readable: false };
}
