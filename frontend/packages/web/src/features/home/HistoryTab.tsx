import React, { useCallback, useEffect, useRef, useState } from 'react';
import { Button, Card, Flex, Input, Select, Typography } from 'antd';
import { LariEmptyState } from '../../design-system/components/LariEmptyState';
import { LariPageSkeleton } from '../../design-system/components/LariPageSkeleton';
import { LariStatusTag } from '../../design-system/components/LariStatusTag';
import { useApiRequest } from '../../hooks/useApiRequest';
import { AdminLoadFailure, useLoadFailure } from '../admin/loadFailure';
import { useTenantUserOptions } from '../admin/useTenantUserOptions';
import { formatDisplayDate } from '../../utils/formatting';
import { humanize } from '../../utils/labels';
import { msg, t } from '../../i18n';
import type { UserAccessProfile } from '../../types';
import { ACTION_LABELS, DETAIL_LABELS, PROFILE_LABELS, STATE_LABELS, type HomeEntity, type HomeHistoryItem } from './types';

const CHANNELS: Readonly<Record<string, string>> = {
  console: msg('Chat'), whatsApp: msg('WhatsApp'), telegram: msg('Telegram'), alexa: msg('Alexa'), other: msg('Other'),
};
const RESULTS: Readonly<Record<string, string>> = {
  succeeded: msg('Carried out'), refused: msg('Refused'), pending: msg('Waiting for approval'), failed: msg('Failed'),
};
/** A confirmation record by what became of its question. */
const CONFIRMATIONS: Readonly<Record<string, string>> = {
  confirmation: msg('Asked for confirmation'), confirmation_confirmed: msg('Confirmed'), confirmation_expired: msg('Expired'),
};
const RESULT_TONES = { succeeded: 'success', refused: 'warning', pending: 'info', failed: 'error' } as const;

const stateName = (state: string) => (STATE_LABELS[state] ? t(STATE_LABELS[state]) : state);

/** Where an in-between state was heading: the line says that, and that the end was not confirmed. */
const HEADED_TO: Readonly<Record<string, string>> = { locking: 'locked', unlocking: 'unlocked', opening: 'open', closing: 'closed' };

const isQuestion = (item: HomeHistoryItem) => item.result === 'pending' && Boolean(item.detail?.startsWith('confirmation'));

/** One line per action: a question or request that a later line answers is left out. */
function finalLines(items: readonly HomeHistoryItem[]) {
  return items.filter((item) => {
    if (item.result !== 'pending') return true;
    return !items.some((other) => {
      if (other === item || other.result === 'pending') return false;
      if (item.approvalId && other.approvalId === item.approvalId) return true;
      return item.detail === 'confirmation_confirmed' && other.userId === item.userId && other.channel === item.channel
        && other.entityId === item.entityId && other.action === item.action && Date.parse(other.at) >= Date.parse(item.at);
    });
  });
}

const toneOf = (item: HomeHistoryItem) => {
  if (item.detail === 'confirmation_expired') return 'neutral';
  if (item.detail === 'confirmation_confirmed') return 'success';
  return RESULT_TONES[item.result as keyof typeof RESULT_TONES];
};

function stateChange({ stateBefore, stateAfter, result }: HomeHistoryItem) {
  if (!stateBefore || !stateAfter) return null;
  const after = (result === 'succeeded' ? HEADED_TO[stateAfter] : undefined) ?? stateAfter;
  const change = stateBefore === after ? stateName(after) : `${stateName(stateBefore)} → ${stateName(after)}`;
  return result === 'succeeded' && after !== stateAfter ? t('{change} (end not confirmed)', { change }) : change;
}

/** Equal requests nobody answered on the same day are one line, at the place of the newest, with how many they were. */
function groupExpired(items: readonly HomeHistoryItem[]) {
  const lines: { item: HomeHistoryItem; times: number; first: string }[] = [];
  const expired = new Map<string, (typeof lines)[number]>();
  for (const item of items) {
    const key = item.detail === 'confirmation_expired'
      ? JSON.stringify([new Date(item.at).toDateString(), item.userId, item.profile, item.channel, item.entityId, item.action, item.voice, item.voiceRecognized])
      : null;
    const same = key ? expired.get(key) : undefined;
    if (same) {
      same.times += 1;
      if (Date.parse(item.at) < Date.parse(same.first)) same.first = item.at;
      continue;
    }
    const line = { item, times: 1, first: item.at };
    lines.push(line);
    if (key) expired.set(key, line);
  }
  return lines;
}

export default function HistoryTab() {
  const requestJson = useApiRequest();
  const failure = useLoadFailure();
  const users = useTenantUserOptions() ?? [];
  const [userId, setUserId] = useState<string>();
  const [channel, setChannel] = useState<string>();
  const [entity, setEntity] = useState('');
  const [entityId, setEntityId] = useState('');
  const [items, setItems] = useState<HomeHistoryItem[] | null>(null);
  const [cursor, setCursor] = useState<string | null>(null);
  const [loading, setLoading] = useState(false);
  const [devices, setDevices] = useState<HomeEntity[]>([]);
  // The device list asks for another permission or a connected home; without it the id is typed.
  useEffect(() => {
    requestJson('/api/home/entities')
      .then((list) => { if (Array.isArray(list)) setDevices(list as HomeEntity[]); })
      .catch(() => undefined);
  }, [requestJson]);
  // An older answer never overwrites the one of the filters chosen after it.
  const latest = useRef(0);

  const load = useCallback(async (after: string | null) => {
    const request = ++latest.current;
    const query = new URLSearchParams();
    if (userId) query.set('userId', userId);
    if (channel) query.set('channel', channel);
    if (entityId) query.set('entityId', entityId);
    if (after) query.set('cursor', after);
    const text = query.toString();
    setLoading(true);
    try {
      const page = await requestJson(`/api/home/history${text ? `?${text}` : ''}`) as {
        items: HomeHistoryItem[]; nextCursor: string | null;
      };
      if (request !== latest.current) return;
      setItems((current) => (after ? [...(current ?? []), ...page.items] : page.items));
      setCursor(page.nextCursor);
    } finally {
      if (request === latest.current) setLoading(false);
    }
  }, [requestJson, userId, channel, entityId]);

  useEffect(() => {
    load(null).catch((error: unknown) => failure.fail(error));
  }, [load, failure.attempt]);

  if (failure.failure) {
    return <AdminLoadFailure error={failure.failure.error} subject={t('History')} onRetry={failure.retry} />;
  }

  const userName = (user: UserAccessProfile) => user.displayName || user.email;
  const nameOf = ({ userId: id, voice, profile }: HomeHistoryItem) => {
    // Nobody is on the record: an unrecognized voice says why, an older typed line only says that nothing was kept.
    if (!id || id === 'anonymous') return voice ? t('Not identified (voice not recognized)') : t('No record of who asked');
    const user = users.find((candidate) => candidate.userId === id);
    if (user) return userName(user);
    // The list of people needs its own permission; the profile of who asked is always on the record.
    if (!PROFILE_LABELS[profile]) return t('Unknown person');
    const values = { profile: t(PROFILE_LABELS[profile]) };
    return users.length > 0 ? t('{profile} (not in the list of people)', values) : t('{profile} (name not available)', values);
  };

  const deviceName = (id: string) => {
    const device = devices.find((candidate) => candidate.entityId === id);
    return device && !device.suspiciousName ? device.name : id;
  };

  return (
    <Flex vertical gap="middle" className="casa__item">
      <Flex gap="small" wrap>
        {users.length > 0 && (
          <Select aria-label={t('Person')} placeholder={t('Person')} allowClear showSearch={{ optionFilterProp: 'label' }}
            value={userId} onChange={setUserId} popupMatchSelectWidth={false}
            options={users.map((user) => ({ value: user.userId, label: userName(user) }))} />
        )}
        <Select aria-label={t('Channel')} placeholder={t('Channel')} allowClear value={channel} onChange={setChannel}
          popupMatchSelectWidth={false}
          options={Object.entries(CHANNELS).map(([value, label]) => ({ value, label: t(label) }))} />
        {devices.length > 0 ? (
          <Select aria-label={t('Device')} placeholder={t('Device')} allowClear showSearch={{ optionFilterProp: 'label' }}
            value={entityId || undefined} onChange={(value?: string) => setEntityId(value ?? '')} popupMatchSelectWidth={false}
            options={devices.map((device) => ({ value: device.entityId, label: device.suspiciousName ? device.entityId : device.name }))} />
        ) : (
          <Input.Search aria-label={t('Device id')} placeholder={t('Device id')} value={entity}
            onChange={(event) => setEntity(event.target.value)} onSearch={(value) => setEntityId(value.trim())} />
        )}
      </Flex>

      {!items ? <LariPageSkeleton label={t('Loading history')} rows={6} card /> : items.length === 0 ? (
        <LariEmptyState title={t('Nothing happened yet')} description={t('What people ask the home to do appears here.')} />
      ) : groupExpired(finalLines(items)).map(({ item, times, first }) => (
        <Card key={item.id} size="small" className="casa__item">
          <Flex vertical gap="small" align="flex-start">
            <Typography.Text strong>{`${nameOf(item)} · ${ACTION_LABELS[item.action] ? t(ACTION_LABELS[item.action]) : humanize(item.action)} · ${deviceName(item.entityId)}`}</Typography.Text>
            <Typography.Text type="secondary">
              {[
                formatDisplayDate(item.at),
                t(CHANNELS[item.channel] ?? item.channel),
                item.voice ? (item.voiceRecognized ? t('by voice, recognized') : t('by voice, not recognized')) : t('typed'),
                stateChange(item),
                times > 1 ? t('{count} times, the first on {date}', { count: times, date: formatDisplayDate(first) }) : null,
              ].filter(Boolean).join(' · ')}
            </Typography.Text>
            <LariStatusTag status={item.result} tone={toneOf(item)}
              labels={{ [item.result]: t((item.result === 'pending' && item.detail ? CONFIRMATIONS[item.detail] : undefined) ?? RESULTS[item.result] ?? item.result) }} />
            {item.result === 'pending' && !isQuestion(item) && item.approvalId && (
              <Typography.Link href="/approvals">{t('See the request')}</Typography.Link>
            )}
            {item.detail && (DETAIL_LABELS[item.detail] || item.result === 'failed') && (
              <Typography.Text>{t(DETAIL_LABELS[item.detail] ?? msg('The home did not carry it out.'))}</Typography.Text>
            )}
          </Flex>
        </Card>
      ))}
      {cursor && items && (
        <Flex justify="center">
          <Button loading={loading} onClick={() => load(cursor).catch((error: unknown) => failure.fail(error))}>
            {t('Show more')}
          </Button>
        </Flex>
      )}
    </Flex>
  );
}
