import React, { useCallback, useEffect, useState } from 'react';
import { Alert, Button, Card, Checkbox, Flex, Input, Select, Tag, Typography } from 'antd';
import { LariEmptyState } from '../../design-system/components/LariEmptyState';
import { LariPageSkeleton } from '../../design-system/components/LariPageSkeleton';
import { LariSaveBar } from '../../design-system/components/LariSaveBar';
import { LariStatusTag } from '../../design-system/components/LariStatusTag';
import { useApiRequest } from '../../hooks/useApiRequest';
import { AdminLoadFailure, useLoadFailure } from '../admin/loadFailure';
import { useTenantUserOptions } from '../admin/useTenantUserOptions';
import { msg, t, tn } from '../../i18n';
import type { HomeTabProps } from './HomeAdminPanel';
import { homePeople } from './homePeople';
import { domainLabel, PROFILE_LABELS, READ_ONLY_DOMAINS, RISK_LABELS, STATE_LABELS, type HomeEntity, type HomeRisk } from './types';

const PAGE = 50;
/** Entities Home Assistant makes for itself (clock, events): nobody grants them, so they show only when their type is asked for. */
const BACKGROUND_DOMAINS: ReadonlySet<string> = new Set(['date', 'datetime', 'time', 'event', 'sun', 'zone']);
const RISKS: readonly HomeRisk[] = ['low', 'medium', 'high'];
const FILTER_RISKS: readonly HomeRisk[] = ['read', ...RISKS];
/** What choosing a class in the list of a device does to its risk. */
const RAISE_LABELS: Readonly<Record<string, string>> = {
  low: msg('Lower to low'), medium: msg('Raise to medium'), high: msg('Raise to high'),
};
const RISK_TONES = { read: 'neutral', low: 'success', medium: 'warning', high: 'error' } as const;

/** `user:<id>` or `profile:<name>`, as the address of its list. */
const grantsPath = (subject: string) => {
  const [kind, ...rest] = subject.split(':');
  return `/api/home/grants/${kind}s/${encodeURIComponent(rest.join(':'))}`;
};

export default function EntitiesTab({ onNotice, onError, onOpenConnection, onOpenPeople }: HomeTabProps & {
  onOpenConnection?: () => void;
  onOpenPeople?: () => void;
}) {
  const requestJson = useApiRequest();
  const failure = useLoadFailure();
  const [entities, setEntities] = useState<HomeEntity[] | null>(null);
  const users = useTenantUserOptions() ?? [];
  const [subject, setSubject] = useState<string>();
  const [saved, setSaved] = useState<string[] | null>(null);
  const [granted, setGranted] = useState<ReadonlySet<string>>(new Set());
  const [search, setSearch] = useState('');
  const [area, setArea] = useState<string>();
  const [domain, setDomain] = useState<string>();
  const [risk, setRisk] = useState<HomeRisk>();
  const [shownCount, setShownCount] = useState(PAGE);
  const [saving, setSaving] = useState(false);
  const [ignored, setIgnored] = useState(false);
  // Who has a profile in the house, when the host knows it; null offers everyone.
  const [members, setMembers] = useState<readonly string[] | null>(null);
  const [reviewing, setReviewing] = useState(false);
  // What each profile may use, to say it on the card; null while unknown.
  const [profileGrants, setProfileGrants] = useState<Readonly<Record<string, readonly string[]>> | null>(null);

  useEffect(() => {
    Promise.all(Object.keys(PROFILE_LABELS).map(async (profile) => {
      const body = await requestJson(grantsPath(`profile:${profile}`)) as { entityIds: string[] };
      return [profile, body.entityIds] as const;
    }))
      .then((lists) => setProfileGrants(Object.fromEntries(lists)))
      .catch(() => setProfileGrants(null));
  }, [requestJson]);

  useEffect(() => {
    homePeople()?.memberIds(requestJson).then(setMembers).catch(() => setMembers(null));
  }, [requestJson]);

  const loadEntities = useCallback(
    async () => setEntities(await requestJson('/api/home/entities') as HomeEntity[]),
    [requestJson],
  );

  useEffect(() => {
    loadEntities().catch((error: unknown) => failure.fail(error));
  }, [loadEntities, failure.attempt]);

  const fail = (error: unknown) => onError(error instanceof Error ? error.message : t('The request failed.'));

  const choose = async (next: string) => {
    setSubject(next);
    setSaved(null);
    setGranted(new Set());
    setIgnored(false);
    onError(null);
    try {
      const body = await requestJson(grantsPath(next)) as { entityIds: string[]; ignored?: boolean | null };
      setIgnored(body.ignored === true);
      setSaved(body.entityIds);
      setGranted(new Set(body.entityIds));
    } catch (error) {
      setSubject(undefined);
      fail(error);
    }
  };

  if (failure.failure) {
    return <AdminLoadFailure error={failure.failure.error} subject={t('Devices')} onRetry={failure.retry} />;
  }
  if (!entities) return <LariPageSkeleton label={t('Loading devices')} rows={6} card />;
  if (entities.length === 0) {
    return (
      <LariEmptyState
        title={t('No devices found')}
        description={t('Connect the home in the Connection tab first.')}
        action={onOpenConnection ? { label: t('Go to Connection'), onClick: onOpenConnection } : undefined}
      />
    );
  }

  const dirty = saved !== null && (saved.length !== granted.size || saved.some((id) => !granted.has(id)));
  const unique = (values: (string | null)[]) =>
    [...new Set(values.filter((value): value is string => Boolean(value)))].sort().map((value) => ({ value, label: value }));
  const needle = search.trim().toLowerCase();
  const filtered = entities.filter((entity) =>
    (!area || entity.area === area)
    && (domain ? entity.domain === domain : !BACKGROUND_DOMAINS.has(entity.domain) || granted.has(entity.entityId))
    && (!risk || entity.risk === risk)
    && (!needle || `${entity.name} ${entity.entityId}`.toLowerCase().includes(needle)));
  const lowShown = filtered.filter((entity) => entity.risk === 'low').map((entity) => entity.entityId);

  const toggle = (ids: string[], allow: boolean) => setGranted((current) => {
    const next = new Set(current);
    ids.forEach((id) => (allow ? next.add(id) : next.delete(id)));
    return next;
  });

  const save = async () => {
    if (!subject) return;
    setSaving(true);
    onError(null);
    try {
      const body = await requestJson(grantsPath(subject), {
        method: 'PUT',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ entityIds: [...granted] }),
      }) as { entityIds: string[] };
      setSaved(body.entityIds);
      setGranted(new Set(body.entityIds));
      const [kind, profile] = subject.split(':');
      if (kind === 'profile') setProfileGrants((current) => current && { ...current, [profile]: body.entityIds });
      onNotice(t('Access saved.'));
    } catch (error) {
      fail(error);
    } finally {
      setSaving(false);
    }
  };

  const review = async (entity: HomeEntity, raisedRisk: HomeRisk | null) => {
    onError(null);
    try {
      await requestJson(`/api/home/entities/${encodeURIComponent(entity.entityId)}`, {
        method: 'PUT',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ raisedRisk }),
      });
      await loadEntities();
    } catch (error) {
      fail(error);
    }
  };

  // Marking as reviewed keeps the risk each device already has.
  const reviewAll = async (list: HomeEntity[]) => {
    onError(null);
    setReviewing(true);
    try {
      for (const entity of list) {
        await requestJson(`/api/home/entities/${encodeURIComponent(entity.entityId)}`, {
          method: 'PUT',
          headers: { 'Content-Type': 'application/json' },
          body: JSON.stringify({ raisedRisk: entity.raisedRisk }),
        });
      }
    } catch (error) {
      fail(error);
    } finally {
      await loadEntities().catch(() => undefined);
      setReviewing(false);
    }
  };

  const shown = filtered.slice(0, shownCount);
  const rooms = [...new Set(shown.map((entity) => entity.area || ''))].sort((left, right) => left.localeCompare(right));
  const unreviewed = filtered.filter((entity) => entity.isNew);

  const card = (entity: HomeEntity) => {
    // A suspicious name is text someone wrote to be obeyed: the id is shown instead.
    const name = entity.suspiciousName ? entity.entityId : entity.name;
    const readOnly = READ_ONLY_DOMAINS.has(entity.domain);
    const profiles = profileGrants && Object.entries(PROFILE_LABELS)
      .filter(([profile]) => profileGrants[profile]?.includes(entity.entityId))
      .map(([, label]) => t(label));
    return (
      <Card key={entity.entityId} size="small" className="casa__item">
        <Flex vertical gap="small" align="flex-start">
          <Typography.Text strong>{name}</Typography.Text>
          <Typography.Text type="secondary">
            {[entity.area, t(domainLabel(entity.domain)), STATE_LABELS[entity.state] ? t(STATE_LABELS[entity.state]) : [entity.state, entity.unit].filter(Boolean).join(' ')].filter(Boolean).join(' · ')}
          </Typography.Text>
          <Flex gap="small" wrap>
            <LariStatusTag status={entity.risk} tone={RISK_TONES[entity.risk]}
              labels={{ [entity.risk]: t(RISK_LABELS[entity.risk]) }} />
            {entity.isNew && <Tag>{t('New')}</Tag>}
            {entity.suspiciousName && <Tag>{t('Suspicious name')}</Tag>}
          </Flex>
          {profiles && (
            <Typography.Text type="secondary">
              {profiles.length ? t('Profiles that may use it: {names}', { names: profiles.join(', ') }) : t('No profile may use it')}
            </Typography.Text>
          )}
          {saved !== null && (
            <Checkbox
              checked={granted.has(entity.entityId)}
              aria-label={t('May use {name}', { name })}
              onChange={(event) => toggle([entity.entityId], event.target.checked)}
            >
              {t('May use')}
            </Checkbox>
          )}
          <Flex gap="small" wrap>
            {readOnly ? <Typography.Text type="secondary">{t('Lari only reads this device.')}</Typography.Text> : (
              <Select
                aria-label={t('Stricter risk of {name}', { name })}
                value={entity.raisedRisk ?? ''}
                popupMatchSelectWidth={false}
                onChange={(value: string) => review(entity, (value || null) as HomeRisk | null)}
                options={[
                  // The tag above already says the class: this entry only says it was not raised by hand.
                  { value: '', label: t('Risk: keep') },
                  // The class can only go up, except that a switch may be marked low.
                  ...RISKS.filter((value) => value === entity.raisedRisk
                    || (value === 'low' && entity.domain === 'switch' && entity.risk === 'medium')
                    || RISKS.indexOf(value) > RISKS.indexOf(entity.risk))
                    .map((value) => ({ value: value as string, label: t(RAISE_LABELS[value]) })),
                ]}
              />
            )}
            {entity.isNew && (
              <Button onClick={() => review(entity, entity.raisedRisk)}>{t('Mark as reviewed')}</Button>
            )}
          </Flex>
        </Flex>
      </Card>
    );
  };

  return (
    <Flex vertical gap="middle" className="casa__item">
      <Typography.Text type="secondary">
        {t('Nothing is allowed by default. Choose a person or a profile and mark what they may use.')}
      </Typography.Text>
      {/* Listing people needs its own permission; without it the three profiles are still offered. */}
      <Select
        aria-label={t('Person or profile')}
        placeholder={t('Choose a person or profile')}
        showSearch={{ optionFilterProp: 'label' }}
        value={subject}
        disabled={dirty}
        onChange={choose}
        options={[
          {
            label: t('People'),
            options: users.filter((user) => user.isActive && !user.isServiceAccount && (members === null || members.includes(user.userId)))
              .map((user) => ({ value: `user:${user.userId}`, label: user.displayName || user.email })),
          },
          {
            label: t('Profiles'),
            options: Object.entries(PROFILE_LABELS).map(([value, label]) => ({ value: `profile:${value}`, label: t(label) })),
          },
        ]}
      />
      {members !== null && onOpenPeople && (
        <Flex>
          <Button type="link" size="small" onClick={onOpenPeople}>{t('Add to the house')}</Button>
        </Flex>
      )}
      {ignored && (
        <Alert type="warning" showIcon title={t('This person has no profile in the house, so they count as a visitor and their own list is not used. Give them a profile in Household first.')} />
      )}

      <Flex gap="small" wrap>
        <Input aria-label={t('Search devices')} placeholder={t('Search devices')} value={search}
          onChange={(event) => setSearch(event.target.value)} />
        <Select aria-label={t('Room')} placeholder={t('Room')} allowClear value={area} onChange={setArea}
          options={unique(entities.map((entity) => entity.area))} popupMatchSelectWidth={false} />
        <Select aria-label={t('Type')} placeholder={t('Type')} allowClear value={domain} onChange={setDomain}
          options={unique(entities.map((entity) => entity.domain)).map((option) => ({ ...option, label: t(domainLabel(option.value)) }))} popupMatchSelectWidth={false} />
        <Select aria-label={t('Risk')} placeholder={t('Risk')} allowClear value={risk} onChange={setRisk}
          options={FILTER_RISKS.map((value) => ({ value, label: t(RISK_LABELS[value]) }))} popupMatchSelectWidth={false} />
      </Flex>

      {saved !== null && (
        <Flex gap="small" wrap>
          <Button disabled={lowShown.length === 0} onClick={() => toggle(lowShown, true)}>{t('Allow all low risk shown')}</Button>
          <Button onClick={() => toggle(filtered.map((entity) => entity.entityId), false)}>{t('Remove all shown')}</Button>
        </Flex>
      )}

      <Typography.Text type="secondary">
        {[tn(filtered.length, '{count} device', '{count} devices'), unreviewed.length > 1 ? t('{total} new', { total: unreviewed.length }) : null].filter(Boolean).join(', ')}
      </Typography.Text>
      {unreviewed.length > 1 && (
        <Flex>
          <Button loading={reviewing} onClick={() => void reviewAll(unreviewed)}>
            {t('Mark the new ones as reviewed ({total})', { total: unreviewed.length })}
          </Button>
        </Flex>
      )}
      {rooms.map((room) => {
        const inRoom = shown.filter((entity) => (entity.area || '') === room);
        const fresh = inRoom.filter((entity) => entity.isNew);
        const title = room || t('No room');
        return (
          <section key={room} aria-label={title}>
            <Flex gap="small" align="center" wrap>
              <Typography.Title level={5}>{title}</Typography.Title>
              {!room && <Typography.Text type="secondary">{t('Set the rooms in Home Assistant.')}</Typography.Text>}
              {fresh.length > 1 && (
                <Button type="link" size="small" disabled={reviewing} onClick={() => void reviewAll(fresh)}>
                  {t('Mark the room as reviewed')}
                </Button>
              )}
            </Flex>
            <div className="casa__grid">{inRoom.map(card)}</div>
          </section>
        );
      })}
      {filtered.length > shownCount && (
        <Flex justify="center">
          <Button onClick={() => setShownCount((count) => count + PAGE)}>{t('Show more')}</Button>
        </Flex>
      )}
      <LariSaveBar dirty={dirty} saving={saving} onSave={() => void save()} onDiscard={() => setGranted(new Set(saved ?? []))} />
    </Flex>
  );
}
