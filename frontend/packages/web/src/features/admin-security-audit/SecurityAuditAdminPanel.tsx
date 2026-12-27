import React, { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { useApiRequest } from '../../hooks/useApiRequest';
import { AdminLoadFailure, useLoadFailure } from '../admin/loadFailure';
import { useTenantUserOptions } from '../admin/useTenantUserOptions';
import { LariAuditTrailPanel } from '../../design-system/components/LariAuditTrailPanel';
import {
  LariDateTimeCell,
  LariFormField as FormField,
  LariFormSelect as FormSelect,
} from '../../design-system/components';
import { LariSettingToggle } from '../../design-system/components/LariSettingToggle';
import { lariIcons } from '../../design-system/icons/lariIcons';
import { SecurityAuditAction, SecurityAuditEntry } from '../../types';
import { LariStatusTag } from '../../design-system/components/LariStatusTag';
import { DatePicker, Input } from 'antd';
import { LariAlert } from '../../design-system/components/LariAlert';
import { LariLoadMoreButton } from '../../design-system/components/LariLoadMoreButton';
import type { Dayjs } from 'dayjs';
import { ALL_EVENTS, auditSearchParams, describeAuditMatches } from './auditFilter';
import { AuditActorCell } from './AuditActorCell';
import { describeAuditActor } from './auditActor';
import { AuditDetailCell } from './AuditDetailCell';
import { useAccessCatalog } from '../admin-access-profiles/useAccessCatalog';
import { auditActionSentence } from './auditDetail';
import { LariPageSkeleton } from '../../design-system/components/LariPageSkeleton';
import { msg, t } from '../../i18n';

const AuditIcon = lariIcons.audit;

const dangerActions: readonly string[] = [
  'LoginFailed',
  'AccountLockedOut',
  'MfaChallengeFailed',
  'PasswordChangeFailed',
  'PasswordResetIssued',
  'PasswordReset',
  'ToolApprovalRejected',
  'BackgroundActionFailed',
  'BackgroundActionRejected',
  'ExecutionFailed',
  'ModuleInvocationFailed',
  'McpOAuthAuthorizationFailed',
];

const warningActions: readonly string[] = [
  'MfaDisabled',
  'MfaEnrollmentStarted',
  'TenantSuspended',
  'TenantDeleted',
  'AccessGrantRefused',
  'MemoriesErasedByOther',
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
  LoginSucceeded: msg('Login succeeded'),
  LoginFailed: msg('Login failed'),
  AccountLockedOut: msg('Account locked out'),
  MfaEnrollmentStarted: msg('Two-step verification setup started'),
  MfaEnabled: msg('Two-step verification turned on'),
  MfaDisabled: msg('Two-step verification turned off'),
  MfaChallengeSucceeded: msg('Two-step code accepted'),
  MfaChallengeFailed: msg('Two-step code wrong'),
  MfaRecoveryCodeUsed: msg('Recovery code used'),
  ExternalLoginLinked: msg('External login linked'),
  TenantCreated: msg('Organization created'),
  TenantSuspended: msg('Organization suspended'),
  TenantDeleted: msg('Organization deleted'),
  TenantSwitched: msg('Organization switched'),
  TenantModeChanged: msg('Organization mode changed'),
  TenantAccessChanged: msg('Organization access changed'),
  PasswordChanged: msg('Password changed'),
  PasswordChangeFailed: msg('Password change failed'),
  SignedOut: msg('Signed out'),
  SignedOutEverywhere: msg('Signed out everywhere'),
  OtherSessionsRevoked: msg('Other sessions ended'),
  VoiceConsentAccepted: msg('Voice notice accepted'),
  VoiceTranscribed: msg('Audio transcribed'),
  VoiceSettingsChanged: msg('Voice settings changed'),
  VoiceSynthesized: msg('Reply read aloud'),
  OAuthClientChanged: msg('Account linking settings changed'),
  OAuthLinkAuthorized: msg('Account linked'),
  OAuthLinkRefused: msg('Account linking refused'),
  OAuthLinkRevoked: msg('Linked device removed'),
  OAuthReplayDetected: msg('Reused linking token blocked'),
  AlexaVoiceLinked: msg('Voice linked'),
  AlexaVoiceUnlinked: msg('Voice unlinked'),
  TelegramBotTokenChanged: msg('Telegram bot token changed'),
  PasswordResetIssued: msg('Password reset link created'),
  PasswordReset: msg('Password reset'),
  ProfileUpdated: msg('Profile updated'),
  AccessProfileCreated: msg('Access profile created'),
  AccessProfileUpdated: msg('Access profile updated'),
  AccessProfileDeleted: msg('Access profile deleted'),
  UserAccessChanged: msg('User access changed'),
  UserDeleted: msg('User deleted'),
  UserDataErased: msg('User data erased'),
  PlanSettingsChanged: msg('Plan limits changed'),
  AccessGrantRefused: msg('Access change refused'),
  ExecutionSucceeded: msg('Run completed'),
  ExecutionFailed: msg('Run failed'),
  ExecutionIncomplete: msg('Run waiting for approval'),
  ModuleInvocationSucceeded: msg('Module call succeeded'),
  ModuleInvocationFailed: msg('Module call failed'),
  ControlPlaneQuerySucceeded: msg('Module question answered'),
  ControlPlaneQueryFailed: msg('Module question failed'),
  ToolApprovalGranted: msg('Action approved'),
  ToolApprovalRejected: msg('Action rejected'),
  IntegrationCredentialMigrated: msg('Integration credential moved'),
  IntegrationCredentialMigrationFailed: msg('Integration credential move failed'),
  PricingOverrideSet: msg('Price changed'),
  PricingOverrideRemoved: msg('Custom price removed'),
  BackgroundActionRequested: msg('Background action requested'),
  BackgroundActionApproved: msg('Background action approved'),
  BackgroundActionRejected: msg('Background action rejected'),
  BackgroundActionCancelled: msg('Background action cancelled'),
  BackgroundActionExpired: msg('Background action expired'),
  BackgroundActionSucceeded: msg('Background action done'),
  BackgroundActionFailed: msg('Background action failed'),
  AgentOverrideSet: msg('Agent customized'),
  AgentOverrideReset: msg('Agent reset to default'),
  AgentCreated: msg('Agent created'),
  AgentUpdated: msg('Agent changed'),
  AgentDeleted: msg('Agent deleted'),
  AgentRunLimitsChanged: msg('Agent run limits changed'),
  UsageRepriced: msg('Usage repriced'),
  UsageRecomputed: msg('Usage recalculated'),
  UsageExportRun: msg('Usage exported'),
  RunHistoryListed: msg('Run history viewed'),
  McpOAuthAuthorizationStarted: msg('Tool server sign-in started'),
  McpOAuthConnected: msg('Tool server connected'),
  McpOAuthAuthorizationFailed: msg('Tool server sign-in failed'),
  McpOAuthReauthorizationRequired: msg('Tool server needs sign-in again'),
  McpOAuthDisconnected: msg('Tool server disconnected'),
  McpOAuthClientRegistered: msg('Tool server app registered'),
  MemoryGraphViewed: msg('Memory map viewed'),
  MemoryGraphMemoryRead: msg('Memory read'),
  MemoryGraphJobsRetried: msg('Memory jobs retried'),
  MemoryExported: msg('Memories exported'),
  MemoryGraphPolicyChanged: msg('Memory map rules changed'),
  MemoryEmbeddingPolicyChanged: msg('Memory search rules changed'),
  MemoryEmbeddingReindexStarted: msg('Memory reindex started'),
  MemoryEmbeddingReindexCancelled: msg('Memory reindex cancelled'),
  MemoryVectorJobsRequeued: msg('Memory jobs queued again'),
  KnowledgeSourceDownloaded: msg('Knowledge file downloaded'),
  PersonalTokenCreated: msg('Personal token created'),
  PersonalTokenRevoked: msg('Personal token revoked'),
  WebhookCreated: msg('Webhook created'),
  WebhookChanged: msg('Webhook changed'),
  WebhookSecretRotated: msg('Webhook secret replaced'),
  WebhookDeleted: msg('Webhook deleted'),
  WebhookResent: msg('Webhook sent again'),
  ChannelSenderLinked: msg('Channel sender linked'),
  ChannelSenderRevoked: msg('Channel sender link revoked'),
  ChannelApprovalRefused: msg('Channel reply not accepted'),
  WhatsAppSettingsChanged: msg('WhatsApp settings changed'),
  HomeConnectionChanged: msg('Home connection changed'),
  HomeGrantsChanged: msg('Home entity access changed'),
  ChannelSenderConfirmed: msg('Channel number confirmed'),
  ChannelSenderRefused: msg('Channel confirmation code refused'),
  ChannelSenderPaused: msg('Channel sender link paused'),
  ChannelSenderResumed: msg('Channel sender link resumed'),
  WhatsAppSpendWarning: msg('WhatsApp spend warning'),
  ChannelSenderPermissionsChanged: msg('Channel sender permissions changed'),
  SecretRecryptionStarted: msg('Secret re-encryption started'),
  MemoriesBrowsed: msg('Memories viewed'),
  MemoriesListedByOther: msg("Another user's memories viewed"),
  MemoriesErasedByOther: msg("Another user's memories erased"),
};

/** The browser and system a user agent names; the text itself when it names neither. */
export function browserName(userAgent: string): string {
  const browser = [['Edg/', 'Edge'], ['OPR/', 'Opera'], ['Firefox/', 'Firefox'], ['Chrome/', 'Chrome'], ['Safari/', 'Safari']]
    .find(([mark]) => userAgent.includes(mark!))?.[1];
  const system = [['Android', 'Android'], ['iPhone', 'iOS'], ['iPad', 'iOS'], ['Windows', 'Windows'], ['Mac OS', 'macOS'], ['Linux', 'Linux']]
    .find(([mark]) => userAgent.includes(mark!))?.[1];
  // A call made by a program (the Node client, a script) is not a browser.
  if (!browser && !system && /^(node|undici)\b/i.test(userAgent)) return t('Application');
  return [browser, system].filter(Boolean).join(' · ') || userAgent.slice(0, 40);
}

/** An address of this machine or of a private network, such as the one the cluster gives its own calls. */
export function isInternalAddress(address: string): boolean {
  const ip = address.trim().toLowerCase().replace(/^::ffff:/, '');
  return /^(10\.|127\.|192\.168\.|169\.254\.|172\.(1[6-9]|2\d|3[01])\.)/.test(ip) || ip === '::1' || /^(f[cd][0-9a-f]{2}|fe80):/.test(ip);
}

const EVENT_PARAM = 'auditEvent';
const SHOW_SIGN_INS_PARAM = 'showSignIns';
const SHOW_VIEWS_PARAM = 'showViews';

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

/** Views (who looked at run history or the memory map) are hidden unless the URL says `showViews=1`. */
function readHideViews(): boolean {
  try {
    return new URLSearchParams(window.location.search).get(SHOW_VIEWS_PARAM) !== '1';
  } catch {
    return true;
  }
}

function writeFilterToUrl(eventFilter: string, hideSignIns: boolean, hideViews: boolean) {
  try {
    const url = new URL(window.location.href);
    if (eventFilter === ALL_EVENTS) url.searchParams.delete(EVENT_PARAM);
    else url.searchParams.set(EVENT_PARAM, eventFilter);
    if (hideSignIns) url.searchParams.delete(SHOW_SIGN_INS_PARAM);
    else url.searchParams.set(SHOW_SIGN_INS_PARAM, '1');
    if (hideViews) url.searchParams.delete(SHOW_VIEWS_PARAM);
    else url.searchParams.set(SHOW_VIEWS_PARAM, '1');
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
  const [hideViews, setHideViews] = useState(readHideViews);
  const [query, setQuery] = useState('');
  // The search text sent to the server: what was typed, once the typing pauses.
  const [search, setSearch] = useState('');
  const [range, setRange] = useState<[Dayjs | null, Dayjs | null] | null>(null);
  const [userId, setUserId] = useState('');
  const [address, setAddress] = useState('');
  const [sourceIp, setSourceIp] = useState('');
  const [limit, setLimit] = useState(50);
  const [isLoading, setIsLoading] = useState(true);
  const [isRefreshing, setIsRefreshing] = useState(false);
  // Null: the server said nothing is older. Undefined: it did not say, so only the page size is known.
  const [nextCursor, setNextCursor] = useState<string | null | undefined>(undefined);
  const [isLoadingMore, setIsLoadingMore] = useState(false);
  const [totalCount, setTotalCount] = useState<number | undefined>(undefined);
  const [moreFailed, setMoreFailed] = useState(false);
  // Counts the reloads from the first page: an older page that answers after one belongs to another list.
  const generationRef = useRef(0);
  const loadedUserRef = useRef('');

  const requestJson = useApiRequest();
  const loadFailure = useLoadFailure();
  // Asked only when a listed entry names a permission of a module, which the console's own list does not have.
  const namesModulePermission = entries.some((entry) => /"permissions?":"(?!lari\.)/i.test(entry.detail ?? ''));
  const { isKnown, labelFor } = useAccessCatalog(namesModulePermission);
  const permissionName = (id: string) => (isKnown(id) ? t(labelFor(id)) : undefined);
  const users = useTenantUserOptions();
  // Someone who may read the trail but not the user list still picks a person: the ones the loaded events name.
  const seenPeopleRef = useRef(new Map<string, string>());
  const filterUsers = useMemo(() => {
    if (users?.length) return users;
    for (const entry of entries) {
      if (!entry.userId) continue;
      const actor = describeAuditActor(entry, users);
      if (actor.readable) seenPeopleRef.current.set(entry.userId, actor.text);
    }
    const seen = Array.from(seenPeopleRef.current, ([userId, displayName]) => ({ userId, displayName }));
    return seen.length > 0 ? seen : undefined;
  }, [entries, users]);

  const readPage = useCallback(async (userIdFilter: string, cursor?: string) => {
    const query = auditSearchParams(
      { eventFilter, hideSignIns, hideViews, query: search, sourceIp, from: range?.[0]?.toDate(), to: range?.[1]?.toDate() },
      Object.entries(actionLabels).map(([action, label]) => [action, t(label)] as const),
    );
    query.set('limit', String(limit));
    if (userIdFilter) query.set('userId', userIdFilter);
    if (cursor) query.set('cursor', cursor);
    let next: string | null | undefined;
    let total: number | undefined;
    const data = await requestJson(`/api/admin/security-audit?${query.toString()}`, undefined, (response) => {
      const hasMore = response.headers?.get('X-Lari-Has-More');
      if (hasMore) next = hasMore === 'true' ? response.headers.get('X-Lari-Next-Cursor') : null;
      const counted = response.headers?.get('X-Lari-Total-Count');
      if (counted) total = Number(counted);
    }) as SecurityAuditEntry[];
    return { data, next: next as string | null | undefined, total: total as number | undefined };
  }, [eventFilter, hideSignIns, hideViews, limit, range, requestJson, search, sourceIp]);

  const load = useCallback(async (userIdFilter: string = userId) => {
    const generation = ++generationRef.current;
    setIsRefreshing(true);
    setIsLoadingMore(false);
    setMoreFailed(false);
    try {
      const page = await readPage(userIdFilter.trim());
      if (generation !== generationRef.current) return;
      loadedUserRef.current = userIdFilter.trim();
      setEntries(page.data);
      setNextCursor(page.next);
      setTotalCount(page.total);
    } catch (error) {
      if (generation === generationRef.current) loadFailure.fail(error);
    } finally {
      if (generation === generationRef.current) setIsRefreshing(false);
    }
  }, [loadFailure.fail, readPage, userId]);

  const loadMore = async () => {
    if (!nextCursor) return;
    const generation = generationRef.current;
    setIsLoadingMore(true);
    setMoreFailed(false);
    try {
      // The cursor continues the list of the user it was read for, not one still being typed in the filter.
      const page = await readPage(loadedUserRef.current, nextCursor);
      if (generation !== generationRef.current) return;
      setEntries((current) => [...current, ...page.data]);
      setNextCursor(page.next);
      setTotalCount(page.total);
    } catch {
      if (generation === generationRef.current) setMoreFailed(true);
    } finally {
      if (generation === generationRef.current) setIsLoadingMore(false);
    }
  };

  useEffect(() => {
    const timer = window.setTimeout(() => setSearch(query.trim()), 300);
    return () => window.clearTimeout(timer);
  }, [query]);

  useEffect(() => {
    const timer = window.setTimeout(() => setSourceIp(address.trim()), 300);
    return () => window.clearTimeout(timer);
  }, [address]);

  // Only the first read shows the skeleton; a change of filters refreshes the table in place.
  useEffect(() => {
    load().finally(() => setIsLoading(false));
    // Re-fetch automatically when the limit or a filter changes. The user filter applies when a user is picked from the list;
    // a typed id applies on blur or Enter instead of per keystroke (see the filter below).
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [limit, eventFilter, hideSignIns, hideViews, search, sourceIp, range, loadFailure.attempt]);

  useEffect(() => {
    writeFilterToUrl(eventFilter, hideSignIns, hideViews);
  }, [eventFilter, hideSignIns, hideViews]);

  const narrowed = Boolean(search || sourceIp || range || eventFilter !== ALL_EVENTS);

  if (isLoading) {
    return (
      <div className="admin-stack">
        <LariPageSkeleton label={t('Loading audit trail')} rows={6} card />
      </div>
    );
  }

  if (loadFailure.failure) {
    return <AdminLoadFailure error={loadFailure.failure.error} subject={t('Audit')} onRetry={loadFailure.retry} />;
  }

  return (
    <div className="admin-stack">
      <LariAuditTrailPanel
        icon={<span className="lari-u-font-size-18px"><AuditIcon aria-hidden /></span>}
        title={t('Security audit trail')}
        description={
          <>
            {t('Who signed in, and who changed access, approvals or settings in your organization. Passwords and security codes are never recorded.')}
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
        users={filterUsers}
        onUserIdFilterCommit={(selectedUserId) => void load(selectedUserId)}
        limit={limit}
        onLimitChange={setLimit}
        entries={entries}
        totalCount={totalCount}
        hasMore={nextCursor === undefined ? undefined : Boolean(nextCursor)}
        footer={(
          <>
            {moreFailed ? <LariAlert tone="error">{t('Could not load more events. Try again.')}</LariAlert> : null}
            <LariLoadMoreButton cursor={nextCursor} loading={isLoadingMore} onClick={() => void loadMore()} />
          </>
        )}
        extraFilters={(
          <>
          <FormField label={t('Search')}>
            <Input
              allowClear
              aria-label={t('Search the audit trail')}
              placeholder={t('Login, detail or event')}
              value={query}
              onChange={(event) => setQuery(event.target.value)}
            />
          </FormField>
          <FormField label={t('IP address')}>
            <Input
              allowClear
              aria-label={t('IP address')}
              placeholder={t('Exact address')}
              value={address}
              onChange={(event) => setAddress(event.target.value)}
            />
          </FormField>
          <FormField label={t('Dates')}>
            <DatePicker.RangePicker
              allowClear
              aria-label={t('Audit date range')}
              value={range}
              onChange={(next) => setRange(next)}
              disabledDate={(day) => day.isAfter(new Date(), 'day')}
            />
          </FormField>
          <FormField label={t('Event type')}>
            <FormSelect
              aria-label={t('Audit event type')}
              value={eventFilter}
              onChange={(event) => setEventFilter(event.target.value || ALL_EVENTS)}
            >
              <option value={ALL_EVENTS}>{t('All events')}</option>
              {Object.entries(actionLabels).map(([type, label]) => (
                <option key={type} value={type}>{t(label)}</option>
              ))}
            </FormSelect>
          </FormField>
          </>
        )}
        filterOptions={(
          <>
            <LariSettingToggle
              title={t('Hide sign-ins')}
              description={t('Failed sign-ins and lockouts always stay visible.')}
              checked={hideSignIns}
              onChange={setHideSignIns}
            />
            <LariSettingToggle
              title={t('Hide views')}
              description={t("Opening run history or the memory map. Views of another user's memories always stay visible.")}
              checked={hideViews}
              onChange={setHideViews}
            />
          </>
        )}
        filterSummary={describeAuditMatches(narrowed, totalCount)}
        columns={[
          { header: t('When'), kind: 'date', render: (entry: SecurityAuditEntry) => <LariDateTimeCell display value={entry.timestamp} /> },
          // One column for who acted. What the event is about is in the Detail, once.
          { header: t('Who'), kind: 'text', width: 150, priority: 1, minWidth: 90, render: (entry: SecurityAuditEntry) => <AuditActorCell entry={entry} users={users} /> },
          {
            header: t('Event'),
            kind: 'status',
            width: 170,
            render: (entry: SecurityAuditEntry) => {
              // A module's own sentence is wrapped text: a status tag is for the few words of the built-in events.
              const sentence = auditActionSentence(entry.detail);
              return sentence ? <span>{sentence}</span> : (
                <LariStatusTag status={entry.action} tone={auditActionTone(entry.action)} labels={Object.fromEntries(Object.entries(actionLabels).map(([action, label]) => [action, t(label)]))} />
              );
            },
          },
          { header: t('IP address'), kind: 'text', width: 130, minWidth: 120, priority: 3, render: (entry: SecurityAuditEntry) => (entry.sourceIp && !isInternalAddress(entry.sourceIp) ? entry.sourceIp : '—') },
          { header: t('Browser'), kind: 'text', width: 160, priority: 3, render: (entry: SecurityAuditEntry) => entry.userAgent ? <span title={entry.userAgent}>{browserName(entry.userAgent)}</span> : '—' },
          { header: t('Detail'), minWidth: 300, render: (entry: SecurityAuditEntry) => <AuditDetailCell detail={entry.detail} users={users} permissionName={permissionName} /> },
        ]}
      />
    </div>
  );
}






