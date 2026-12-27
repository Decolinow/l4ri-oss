import React from 'react';
import { Button, Skeleton, Typography } from 'antd';
import type { AccessProfileUsage } from '../../types';
import { t, tn } from '../../i18n';

export type UsageStatus = 'loading' | 'ready' | 'error';

const MAX_NAMES = 8;

/** "4 users, 1 agent", "2 users", or "Not used yet": the totals of what references a profile. */
export function usageSummary(usage: AccessProfileUsage): string {
  const parts = [
    usage.userCount > 0 ? tn(usage.userCount, '{count} user', '{count} users') : null,
    usage.agentCount > 0 ? tn(usage.agentCount, '{count} agent', '{count} agents') : null,
  ].filter((part): part is string => part !== null);
  return parts.length > 0 ? parts.join(', ') : t('Not used by any user or agent');
}

/** True when anything references the profile, which is what blocks deleting it. */
export function isInUse(usage: AccessProfileUsage): boolean {
  return usage.userCount > 0 || usage.agentCount > 0 || usage.registrationDefault;
}

function UsageLink({ href, onNavigate, children }: { href: string; onNavigate?: (path: string) => void; children: React.ReactNode }) {
  return (
    <a
      href={href}
      onClick={(event) => {
        if (!onNavigate || event.metaKey || event.ctrlKey || event.shiftKey || event.altKey || event.button !== 0) return;
        event.preventDefault();
        onNavigate(href);
      }}
    >
      {children}
    </a>
  );
}

function NameList({ names, total, children }: { names: React.ReactNode[]; total: number; children: string }) {
  if (names.length === 0) return null;
  const shown = names.slice(0, MAX_NAMES);
  return (
    <p className="lari-access-usage__group">
      <span className="lari-access-usage__group-label">{children}</span>
      {shown.map((name, position) => (
        <React.Fragment key={position}>
          {position > 0 ? ', ' : ' '}
          {name}
        </React.Fragment>
      ))}
      {total > shown.length ? ` ${t('and {count} more', { count: total - shown.length })}` : ''}
    </p>
  );
}

/**
 * The "Used by" panel of the editor and the delete dialog: how many users and agents reference the profile (the totals),
 * the first names of each as links to their screens, and a line when the profile is a registration default.
 */
export function AccessProfileUsagePanel({
  usage,
  status,
  onRetry,
  onNavigate,
}: {
  usage: AccessProfileUsage | null;
  status: UsageStatus;
  onRetry?: () => void;
  onNavigate?: (path: string) => void;
}) {
  return (
    <section className="lari-access-usage" aria-label={t('Used by')}>
      <Typography.Text strong className="lari-access-usage__title">{t('Used by')}</Typography.Text>
      {status === 'loading' ? <Skeleton active paragraph={{ rows: 1 }} title={false} /> : null}
      {status === 'error' ? (
        <Typography.Text type="secondary">
          {t('Could not load what uses this profile.')}{' '}
          {onRetry ? <Button type="link" size="small" onClick={onRetry}>{t('Retry')}</Button> : null}
        </Typography.Text>
      ) : null}
      {status === 'ready' && usage ? (
        <>
          <p className="lari-access-usage__summary">{usageSummary(usage)}</p>
          <NameList
            total={usage.userCount}
            names={usage.users.map((user) => (
              <UsageLink key={user.userId} href="/admin/users" onNavigate={onNavigate}>
                {user.displayName || user.email}
              </UsageLink>
            ))}
          >
            {t('Users:')}
          </NameList>
          <NameList
            total={usage.agentCount}
            names={usage.agents.map((agent) => (
              <UsageLink key={agent.id} href="/admin/agents" onNavigate={onNavigate}>{agent.name}</UsageLink>
            ))}
          >
            {t('Agents:')}
          </NameList>
          {usage.registrationDefault ? (
            <p className="lari-access-usage__group">
              <span className="lari-access-usage__group-label">{t('Registration default:')}</span>
              {' '}{t('new accounts receive this profile.')}{' '}
              <UsageLink href="/admin" onNavigate={onNavigate}>{t('Open System settings')}</UsageLink>
            </p>
          ) : null}
        </>
      ) : null}
    </section>
  );
}
