import type { AccessProfileRef } from './accessProfiles';

export interface UserAccessProfile {
  userId: string;
  tenantId: string;
  userName: string;
  email: string;
  displayName: string;
  /** Effective value, read-only: the names of the built-in profiles the user holds. */
  roles: string[];
  /** Effective value, read-only: the union of the permissions of the profiles plus the host-level grants. */
  permissions: string[];
  /** The ids of the access profiles the user holds in the tenant: the only access a write replaces. */
  profileIds?: string[];
  /** The same profiles with their names, for display. */
  profiles?: AccessProfileRef[];
  authenticationProviders: string[];
  isActive: boolean;
  createdAt: string;
  updatedAt: string;
  /** Tenant locale (BCP 47). Absent or null on servers that predate tenant presentation settings. */
  locale?: string | null;
  /** Tenant default ISO 4217 currency, or null when none is configured. */
  currency?: string | null;
  /** Tenant IANA time zone. Absent or null on older servers. */
  timeZone?: string | null;
}

export interface AuthenticationStatus {
  requiresBootstrap: boolean;
  tenantMode: 'SingleTenant' | 'MultiTenant';
  tenantId?: string;
  registrationEnabled: boolean;
  passwordRegistrationEnabled: boolean;
  googleAuthenticationEnabled: boolean;
  gitHubAuthenticationEnabled: boolean;
  googleConfigured: boolean;
  gitHubConfigured: boolean;
  /** Tenant presentation settings; absent or null on older servers. */
  locale?: string | null;
  currency?: string | null;
  timeZone?: string | null;
}

export interface TenantAccess {
  tenantId: string;
  displayName: string;
  isFirst: boolean;
  roles: string[];
  permissions: string[];
  profileIds?: string[];
  profiles?: AccessProfileRef[];
}

export interface AuthenticationResult {
  accessToken: string;
  expiresAt: string;
  profile: UserAccessProfile;
}

export interface MfaChallengeResponse {
  mfaRequired: true;
  mfaChallengeCode: string;
}

export type LoginResponse = AuthenticationResult | MfaChallengeResponse;

export function isMfaChallenge(
  response: LoginResponse
): response is MfaChallengeResponse {
  return (response as MfaChallengeResponse).mfaRequired === true;
}

export type SecurityAuditAction =
  | 'LoginSucceeded'
  | 'LoginFailed'
  | 'AccountLockedOut'
  | 'MfaEnrollmentStarted'
  | 'MfaEnabled'
  | 'MfaDisabled'
  | 'MfaChallengeSucceeded'
  | 'MfaChallengeFailed'
  | 'MfaRecoveryCodeUsed'
  | 'ExternalLoginLinked'
  | 'TenantCreated'
  | 'TenantSuspended'
  | 'TenantDeleted'
  | 'TenantSwitched'
  | 'TenantModeChanged'
  | 'TenantAccessChanged'
  | 'PasswordChanged'
  | 'PasswordChangeFailed'
  | 'ProfileUpdated'
  | 'AccessProfileCreated'
  | 'AccessProfileUpdated'
  | 'AccessProfileDeleted'
  | 'UserAccessChanged'
  | 'AccessGrantRefused';

export interface SecurityAuditEntry {
  id: string;
  tenantId: string;
  /** The acting user; null for a sign-in nobody owns (an unknown login) and for events the system causes. */
  userId?: string | null;
  /** What the event is about (a login name, a tool call id, a tenant). Always a string in the API; empty when none is known, so never render it unchecked. */
  identifier: string;
  action: SecurityAuditAction;
  detail: string;
  timestamp: string;
}
