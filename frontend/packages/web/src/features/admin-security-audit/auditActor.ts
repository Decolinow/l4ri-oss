import { describeUser, isRawUserId, noRecordOfWho, shortId, type UserLabelSource } from '../../utils/userLabels';
import type { SecurityAuditEntry } from '../../types';
import { msg, t } from '../../i18n';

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
 * For these events the identifier is what the event is about (a tenant, a tool call, a price override, an access profile), not the person who acted, so
 * it never becomes the Actor; the acting user is `userId`.
 */
const SUBJECT_ACTIONS = /^(Tenant|PricingOverride|ToolApproval|BackgroundAction|AccessProfile)/;

export const SYSTEM_ACTOR = msg('System');
export const UNKNOWN_ACTOR = msg('Unknown');

/** The parts of the product that are recorded by their technical name. */
const MODULE_ACTORS: Record<string, string> = {
  'agent-tools': msg('Agent tools'),
  brands: msg('Brand'),
  'chat-media': msg('Chat videos'),
  'content-sources': msg('Content sources'),
  crm: msg('CRM'),
  'dark-channel': msg('Video studio'),
  'data-acquisition': msg('Research'),
  evals: msg('Evaluations'),
  financial: msg('Finance'),
  fraud: msg('Fraud'),
  guardrails: msg('Safety'),
  'heavy-workers': msg('Media computers'),
  home: msg('House'),
  host: msg('Installation'),
  marketing: msg('Marketing'),
  sales: msg('Sales'),
  security: msg('Security'),
  'social-intelligence': msg('Social monitoring'),
};

const moduleActor = (id: string): AuditActorLabel | undefined =>
  Object.hasOwn(MODULE_ACTORS, id) ? { text: t('System ({module})', { module: t(MODULE_ACTORS[id]) }), readable: false } : undefined;

/** Events a person causes by signing in; without a user or a login they are "Unknown", never "System". */
const SIGN_IN_ACTIONS = /^(Login|Mfa|AccountLockedOut|PasswordChange)/;

/**
 * The Actor of an audit event: the person who did it. A user the tenant list can name wins; for a sign-in the identifier is the login
 * name, which is readable as it is; a user the list cannot name is called by the name recorded in the event; without one the text says there is no record; an event with neither
 * was made by the system. The subject of the event (the tool, the tenant mode) is not here: the Detail column says it once.
 */
export function describeAuditActor(
  entry: Pick<SecurityAuditEntry, 'action' | 'identifier' | 'userId'> & Partial<Pick<SecurityAuditEntry, 'actorName' | 'timestamp'>>,
  users?: readonly UserLabelSource[] | null,
): AuditActorLabel {
  const userId = entry.userId?.trim() ?? '';
  // A client that sent a missing login as JavaScript `undefined`/`null` leaves that word in the trail: it is no identifier.
  const rawIdentifier = (entry.identifier ?? '').trim();
  const written = /^(undefined|null)$/i.test(rawIdentifier) ? '' : rawIdentifier;
  const signIn = SIGN_IN_ACTIONS.test(entry.action);
  // A part of the product, or "every user", is what the event is about, never a person's login.
  const module = !signIn && Object.hasOwn(MODULE_ACTORS, written) ? written : '';
  const identifier = module || written === '*' ? '' : written;
  const isSubjectEvent = SUBJECT_ACTIONS.test(entry.action);

  // A media computer signs what it does with its own id, which names nobody.
  if (userId.startsWith('worker:')) return { text: t('System ({module})', { module: t('Media computers') }), copyValue: userId, readable: false };

  const own = moduleActor(userId) ?? (!userId || userId === 'system' ? moduleActor(module) : undefined);
  if (own) return own;

  const listed = userId ? users?.find((user) => user.userId === userId) : undefined;
  if (listed) {
    const label = describeUser(userId, users);
    const login = identifier && identifier !== label.text && !isSubjectEvent ? t('Login {name}', { name: identifier }) : undefined;
    return { text: label.text, tooltip: login, readable: true };
  }

  const recorded = entry.actorName?.trim();
  if (userId && recorded) {
    const login = identifier && identifier !== recorded && !isSubjectEvent && !isRawUserId(identifier) ? t('Login {name}', { name: identifier }) : undefined;
    return { text: recorded, tooltip: login, readable: true };
  }

  const identifierIsActor = identifier !== '' && !isSubjectEvent && !isRawUserId(identifier) && identifier.length <= 40;
  if (identifierIsActor) return { text: identifier, readable: true };

  // What the server does on its own (seeding, bootstrap) is recorded as the user "system".
  if (userId === 'system') return { text: t(SYSTEM_ACTOR), readable: false };

  if (userId) {
    const label = describeUser(userId, users);
    return label.known
      ? { text: label.text, readable: true }
      : { text: noRecordOfWho(entry.timestamp), tooltip: label.hint ?? t('User {id}', { id: shortId(userId) }), copyValue: userId, readable: false };
  }

  // A sign-in that names nobody was made by somebody we cannot identify, not by the system.
  if (signIn) return { text: t(UNKNOWN_ACTOR), readable: false };
  return { text: t(SYSTEM_ACTOR), readable: false };
}
