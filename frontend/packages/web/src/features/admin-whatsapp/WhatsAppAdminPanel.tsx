import React, { useCallback, useEffect, useState } from 'react';
import { Flex } from 'antd';
import { useApiRequest } from '../../hooks/useApiRequest';
import { AdminLoadFailure, useLoadFailure } from '../admin/loadFailure';
import { PERMISSIONS } from '../admin/adminPermissions';
import { useCanUse } from '../admin/useCanUse';
import { LariTabs } from '../../design-system/components/LariTabs';
import { LariEmptyState } from '../../design-system/components/LariEmptyState';
import { LariPageSkeleton } from '../../design-system/components/LariPageSkeleton';
import { ApiRequestError } from '../../services/http/apiError';
import { t } from '../../i18n';
import type { UserAccessProfile } from '../../types';
import { OverviewTab } from './OverviewTab';
import { NumbersTab } from './NumbersTab';
import { ConnectionTab } from './ConnectionTab';
import { ApprovalsTab, LimitsTab, NoticesTab } from './RulesTabs';
import { WhatsAppSimulatorTab } from './simulatorSlot';
import type { SenderLink, WhatsAppRulesView, WhatsAppSettings } from './types';
import './admin-whatsapp.css';

export type WhatsAppView = 'overview' | 'numbers' | 'approvals' | 'notices' | 'limits' | 'connection' | 'simulator';

const VIEWS: readonly WhatsAppView[] = ['overview', 'numbers', 'approvals', 'notices', 'limits', 'connection', 'simulator'];

/** The section a link asks for (`?tab=notices`); the overview otherwise. */
const viewFromAddress = (): WhatsAppView => {
  const tab = new URLSearchParams(window.location.search).get('tab');
  return VIEWS.find((view) => view === tab) ?? 'overview';
};

export default function WhatsAppAdminPanel({
  onNotice,
  onError,
  onNavigate,
}: {
  onNotice: (message: string) => void;
  onError: (message: string | null) => void;
  onNavigate?: (path: string) => void;
}) {
  const can = useCanUse();
  // Numbers bind identities, so their API (and the user list) asks for user administration.
  const canManageNumbers = can(PERMISSIONS.profilesManage);
  const requestJson = useApiRequest();
  const loadFailure = useLoadFailure();
  const [view, setView] = useState<WhatsAppView>(viewFromAddress);
  const [settings, setSettings] = useState<WhatsAppSettings | null>(null);
  const [links, setLinks] = useState<SenderLink[]>([]);
  const [users, setUsers] = useState<UserAccessProfile[]>([]);
  const [rules, setRules] = useState<WhatsAppRulesView | null>(null);
  const [isLoading, setIsLoading] = useState(true);
  const [notInstalled, setNotInstalled] = useState(false);

  const loadNumbers = useCallback(async () => {
    if (!canManageNumbers) return;
    const [allLinks, allUsers] = await Promise.all([
      requestJson('/api/admin/channels/sender-links'),
      requestJson('/api/admin/users'),
    ]);
    setLinks((allLinks as SenderLink[]).filter((link) => link.channel === 'whatsapp'));
    setUsers(allUsers as UserAccessProfile[]);
  }, [requestJson, canManageNumbers]);

  useEffect(() => {
    setIsLoading(true);
    Promise.all([
      requestJson('/api/admin/channels/whatsapp/settings').then((data) => setSettings(data as WhatsAppSettings)),
      loadNumbers(),
      requestJson('/api/admin/channels/whatsapp/rules').then((data) => {
        const loaded = data as Partial<WhatsAppRulesView> | null;
        setRules(loaded?.rules ? loaded as WhatsAppRulesView : null);
      }),
    ])
      .catch((error: unknown) => {
        if (error instanceof ApiRequestError && error.status === 404) setNotInstalled(true);
        else loadFailure.fail(error);
      })
      .finally(() => setIsLoading(false));
  }, [requestJson, loadNumbers, loadFailure.attempt]);

  if (isLoading) return <LariPageSkeleton label={t('Loading WhatsApp')} rows={6} card />;
  if (notInstalled) {
    return (
      <LariEmptyState
        title={t('WhatsApp is not installed here')}
        description={t('This installation was not set up with the WhatsApp channel. Whoever runs the server has to turn it on.')}
      />
    );
  }
  if (loadFailure.failure) {
    return <AdminLoadFailure error={loadFailure.failure.error} subject="WhatsApp" onRetry={loadFailure.retry} />;
  }
  if (!settings) return null;

  const rulesProps = rules && { view: rules, onSaved: setRules, onNotice, onError };
  const noRules = <LariEmptyState title={t('These settings could not be loaded')} description={t('Reload the page to try again.')} />;

  const Simulator = settings.mode === 'simulator' && can(PERMISSIONS.channelsSimulate) ? WhatsAppSimulatorTab : null;
  const tabs: { id: WhatsAppView; label: string }[] = [
    { id: 'overview', label: t('Overview') },
    { id: 'numbers', label: t('Numbers') },
    { id: 'approvals', label: t('Approvals') },
    { id: 'notices', label: t('Notices') },
    { id: 'limits', label: t('Limits') },
    { id: 'connection', label: t('Connection') },
    ...(Simulator ? [{ id: 'simulator' as const, label: t('Simulator') }] : []),
  ];

  return (
    <Flex vertical gap="middle" className="admin-whatsapp">
      <LariTabs ariaLabel={t('WhatsApp sections')} activeId={view} onChange={(id) => setView(id as WhatsAppView)} tabs={tabs} />
      {view === 'overview' && (
        <OverviewTab settings={settings} spend={rules?.spend ?? null} links={canManageNumbers ? links : null} onOpen={setView} onNavigate={onNavigate} onError={onError} />
      )}
      {view === 'numbers' && (
        canManageNumbers ? (
          <NumbersTab settings={settings} links={links} users={users} reload={loadNumbers} onNotice={onNotice} onError={onError} />
        ) : (
          <LariEmptyState
            title={t('You cannot manage numbers')}
            description={t('Linking a number to a person needs the permission to manage users. Ask an administrator.')}
          />
        )
      )}
      {view === 'approvals' && (rulesProps ? <ApprovalsTab {...rulesProps} onNavigate={onNavigate} /> : noRules)}
      {view === 'notices' && (rulesProps ? <NoticesTab {...rulesProps} /> : noRules)}
      {view === 'limits' && (rulesProps ? <LimitsTab {...rulesProps} /> : noRules)}
      {view === 'connection' && (
        <ConnectionTab settings={settings} users={users} onSaved={setSettings} onNotice={onNotice} onError={onError} />
      )}
      {view === 'simulator' && Simulator && <Simulator settings={settings} onNotice={onNotice} onError={onError} />}
    </Flex>
  );
}
