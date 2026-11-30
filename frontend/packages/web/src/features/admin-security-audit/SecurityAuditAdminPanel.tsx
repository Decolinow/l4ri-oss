import React, { useCallback, useEffect, useMemo, useState } from 'react';
import { useApiRequest } from '../../hooks/useApiRequest';
import { AdminLoadFailure, useLoadFailure } from '../admin/loadFailure';
import { useTenantUserOptions } from '../admin/useTenantUserOptions';
import { AuditTrailPanel } from '../../components/admin/AuditTrailPanel';
import {
  LariDateTimeCell,
  LariFormField as FormField,
  LariFormSelect as FormSelect,
  LariLoading as LoadingState,
} from '../../design-system/components';
import { LariSettingToggle } from '../../design-system/components/LariSettingToggle';
import { lariIcons } from '../../design-system/icons/lariIcons';
import { SecurityAuditAction, SecurityAuditEntry } from '../../types';
import { LariStatusTag } from '../../design-system/components/LariStatusTag';
import { AuditActorCell } from './AuditActorCell';
import { AuditDetailCell } from './AuditDetailCell';

const AuditIcon = lariIcons.audit;

const dangerActions: readonly string[] = [
  'LoginFailed',
  'AccountLockedOut',
  'MfaChallengeFailed',
  'PasswordChangeFailed',
  'ToolApprovalRejected',
  'BackgroundActionFailed',
];

const warningActions: readonly string[] = [
  'MfaDisabled',
  'MfaEnrollmentStarted',
  'TenantSuspended',
  'TenantDeleted',
];

/** Green is for an outcome that is explicitly a success. A sign-in, a switch of tenant or a profile update is just an event. */
const successActions: readonly string[] = [
  'MfaEnabled',
  'PasswordChanged',
  'ToolApprovalGranted',
  'BackgroundActionSucceeded',
];

export function auditActionTone(action: string): 'error' | 'warning' | 'success' | 'neutral' {
  if (dangerActions.includes(action)) return 'error';
  if (warningActions.includes(action)) return 'warning';
  if (successActions.includes(action)) return 'success';
  return 'neutral';
}

const actionLabels: Record<SecurityAuditAction, string> = {
  LoginSucceeded: 'Login succeeded',
  LoginFailed: 'Login failed',
  AccountLockedOut: 'Account locked out',
  MfaEnrollmentStarted: 'MFA: enrollment started',
  MfaEnabled: 'MFA enabled',
  MfaDisabled: 'MFA disabled',
  MfaChallengeSucceeded: 'MFA: challenge succeeded',
  MfaChallengeFailed: 'MFA: challenge failed',
  MfaRecoveryCodeUsed: 'MFA: recovery code used',
  ExternalLoginLinked: 'External login linked',
  TenantCreated: 'Tenant created',
  TenantSuspended: 'Tenant suspended',
  TenantDeleted: 'Tenant deleted',
  TenantSwitched: 'Tenant switched',
  TenantModeChanged: 'Tenant mode changed',
  TenantAccessChanged: 'Tenant access changed',
  PasswordChanged: 'Password changed',
  PasswordChangeFailed: 'Password change failed',
  ProfileUpdated: 'Profile updated',
  AccessProfileCreated: 'Access profile created',
  AccessProfileUpdated: 'Access profile updated',
  AccessProfileDeleted: 'Access profile deleted',
  UserAccessChanged: 'User access changed',
  AccessGrantRefused: 'Access grant refused',
};

const EVENT_PARAM = 'auditEvent';
const SHOW_SIGN_INS_PARAM = 'showSignIns';
const ALL_EVENTS = 'all';

function readEventFilter(): string {
  try {
    return new URLSearchParams(window.location.search).get(EVENT_PARAM)?.trim() || ALL_EVENTS;
  } catch {
    return ALL_EVENTS;
  }
}

/** Successful sign-ins are hidden unless the URL says `showSignIns=1`. */
function readHideSignIns(): boolean {
  try {
    return new URLSearchParams(window.location.search).get(SHOW_SIGN_INS_PARAM) !== '1';
  } catch {
    return true;
  }
}

function writeFilterToUrl(eventFilter: string, hideSignIns: boolean) {
  try {
    const url = new URL(window.location.href);
    if (eventFilter === ALL_EVENTS) url.searchParams.delete(EVENT_PARAM);
    else url.searchParams.set(EVENT_PARAM, eventFilter);
    if (hideSignIns) url.searchParams.delete(SHOW_SIGN_INS_PARAM);
    else url.searchParams.set(SHOW_SIGN_INS_PARAM, '1');
    window.history.replaceState(window.history.state, '', `${url.pathname}${url.search}${url.hash}`);
  } catch {
    // The URL is a convenience; the filter still works without it.
  }
}

export default function SecurityAuditAdminPanel(_props: {
  onError?: (message: string | null) => void;
}) {
  const [entries, setEntries] = useState<SecurityAuditEntry[]>([]);
  const [eventFilter, setEventFilter] = useState(readEventFilter);
  const [hideSignIns, setHideSignIns] = useState(readHideSignIns);
  const [userId, setUserId] = useState('');
  const [limit, setLimit] = useState(50);
  const [isLoading, setIsLoading] = useState(true);
  const [isRefreshing, setIsRefreshing] = useState(false);

  const requestJson = useApiRequest();
  const loadFailure = useLoadFailure();
  const users = useTenantUserOptions();

  const load = useCallback(async (userIdFilter: string = userId) => {
    setIsRefreshing(true);
    try {
      const query = new URLSearchParams({ limit: String(limit) });
      if (userIdFilter.trim()) {
        query.set('userId', userIdFilter.trim());
      }
      const data = await requestJson(
        `/api/admin/security-audit?${query.toString()}`
      ) as SecurityAuditEntry[];
      setEntries(data);
    } catch (error) {
      loadFailure.fail(error);
    } finally {
      setIsRefreshing(false);
    }
  }, [limit, loadFailure.fail, requestJson, userId]);

  useEffect(() => {
    setIsLoading(true);
    load().finally(() => setIsLoading(false));
    // Re-fetch automatically when the limit changes. The user filter applies when a user is picked from the list;
    // a typed id applies on blur or Enter instead of per keystroke (see the filter below).
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [limit, loadFailure.attempt]);

  useEffect(() => {
    writeFilterToUrl(eventFilter, hideSignIns);
  }, [eventFilter, hideSignIns]);

  // The API filters by user and limit only, so the event filters apply to the events loaded. A picked event type wins
  // over the sign-in toggle: choosing "Login succeeded" explicitly shows those rows.
  const eventTypes = useMemo(
    () => Array.from(new Set([...entries.map((entry) => entry.action), ...(eventFilter === ALL_EVENTS ? [] : [eventFilter])])).sort(),
    [entries, eventFilter]
  );
  const visibleEntries = useMemo(() => {
    if (eventFilter !== ALL_EVENTS) return entries.filter((entry) => entry.action === eventFilter);
    return hideSignIns ? entries.filter((entry) => entry.action !== 'LoginSucceeded') : entries;
  }, [entries, eventFilter, hideSignIns]);
  const hiddenCount = entries.length - visibleEntries.length;

  if (isLoading) {
    return (
      <div className="admin-stack">
        <LoadingState className="admin-loading-inline" label="Loading audit trail..." />
      </div>
    );
  }

  if (loadFailure.failure) {
    return <AdminLoadFailure error={loadFailure.failure.error} subject="Audit" onRetry={loadFailure.retry} />;
  }

  return (
    <div className="admin-stack">
      <AuditTrailPanel
        icon={<span className="lari-u-font-size-18px"><AuditIcon /></span>}
        title="Security audit trail"
        description={
          <>
            Logins, lockouts from failed attempts, and the MFA lifecycle (enrollment,
            enablement, disablement, challenges, and recovery codes) for this tenant. Never
            includes passwords, TOTP codes, recovery codes, or tokens.
          </>
        }
        isRefreshing={isRefreshing}
        onRefresh={() => void load()}
        userIdFilter={userId}
        onUserIdFilterChange={setUserId}
        onFilterBlur={() => void load()}
        onFilterKeyDown={(event: React.KeyboardEvent<HTMLInputElement>) => {
          if (event.key === 'Enter') void load();
        }}
        users={users}
        onUserIdFilterCommit={(selectedUserId) => void load(selectedUserId)}
        limit={limit}
        onLimitChange={setLimit}
        entries={visibleEntries}
        loadedCount={entries.length}
        extraFilters={(
          <FormField label="Event type">
            <FormSelect
              aria-label="Audit event type"
              value={eventFilter}
              onChange={(event) => setEventFilter(event.target.value || ALL_EVENTS)}
            >
              <option value={ALL_EVENTS}>All events</option>
              {eventTypes.map((type) => (
                <option key={type} value={type}>{actionLabels[type as SecurityAuditAction] ?? type}</option>
              ))}
            </FormSelect>
          </FormField>
        )}
        filterOptions={(
          <LariSettingToggle
            title="Hide sign-ins"
            description="Failed sign-ins and lockouts always stay visible."
            checked={hideSignIns}
            onChange={setHideSignIns}
          />
        )}
        filterSummary={hiddenCount > 0
          ? `${hiddenCount} event${hiddenCount === 1 ? '' : 's'} hidden by the filters on this page of ${entries.length}.`
          : undefined}
        columns={[
          { header: 'When', kind: 'date', render: (entry: SecurityAuditEntry) => <LariDateTimeCell value={entry.timestamp} /> },
          // One column for who acted. What the event is about is in the Detail, once.
          { header: 'Actor', kind: 'text', width: 200, render: (entry: SecurityAuditEntry) => <AuditActorCell entry={entry} users={users} /> },
          {
            header: 'Event',
            kind: 'status',
            width: 210,
            render: (entry: SecurityAuditEntry) => (
              <LariStatusTag status={entry.action} tone={auditActionTone(entry.action)} labels={actionLabels} />
            ),
          },
          { header: 'Detail', render: (entry: SecurityAuditEntry) => <AuditDetailCell detail={entry.detail} /> },
        ]}
      />
    </div>
  );
}






