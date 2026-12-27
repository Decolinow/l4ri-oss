import React, { useCallback, useEffect, useRef, useState } from 'react';
import { Alert, Button, Select, Switch } from 'antd';
import { useAuth } from '../../app/AuthContext';
import { t } from '../../i18n';
import { useCanUse } from '../admin/useCanUse';
import { zoneNameInSentence } from './zoneName';
import './preferences.css';

/** `GET` and `PUT api/me/channels/whatsapp/notices`. */
interface NoticeChoices {
  approvals: boolean;
  reviews: boolean;
  spend: boolean;
  videos: boolean;
  videoReady: boolean;
  failures: boolean;
  digest: boolean;
  quietHours: boolean;
  quietStart: number;
  quietEnd: number;
  timeZone: string;
}

type Kind = 'approvals' | 'reviews' | 'spend' | 'videos' | 'videoReady' | 'failures' | 'digest';

const PATH = '/api/me/channels/whatsapp/notices';
const HOURS = Array.from({ length: 24 }, (_, hour) => ({ value: hour, label: `${String(hour).padStart(2, '0')}:00` }));

/** Which notices the person wants and when to stay quiet. A server without the route shows nothing. */
export function WhatsAppNoticeChoices() {
  const { apiFetch } = useAuth();
  const canUse = useCanUse();
  const [draft, setDraft] = useState<NoticeChoices | null>(null);
  const [failed, setFailed] = useState(false);
  // One request at a time, in the order chosen, so the last choice wins.
  const queue = useRef(Promise.resolve());
  const latest = useRef<NoticeChoices | null>(null);
  const [result, setResult] = useState<'saved' | 'error' | null>(null);

  const load = useCallback(async () => {
    setFailed(false);
    try {
      const response = await apiFetch(PATH);
      if ([404, 405, 501].includes(response.status)) return;
      if (!response.ok) throw new Error(String(response.status));
      const body = (await response.json()) as NoticeChoices;
      latest.current = body;
      setDraft(body);
    } catch {
      setFailed(true);
    }
  }, [apiFetch]);

  useEffect(() => { void load(); }, [load]);

  if (failed) {
    return (
      <>
        <Alert type="error" showIcon role="alert" title={t('Could not load your notice choices.')} />
        <Button onClick={() => void load()}>{t('Try again')}</Button>
      </>
    );
  }
  if (!draft) return null;

  const save = async (next: NoticeChoices) => {
    try {
      const { timeZone: _zone, ...choices } = next;
      const response = await apiFetch(PATH, {
        method: 'PUT',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify(choices),
      });
      if (!response.ok) throw new Error(String(response.status));
      setResult('saved');
    } catch {
      setResult('error');
    }
  };

  const change = (patch: Partial<NoticeChoices>) => {
    const next = { ...(latest.current ?? draft), ...patch };
    latest.current = next;
    setDraft(next);
    setResult(null);
    // Equal start and end are not a period: they stay on screen until one of them changes.
    if (next.quietHours && next.quietStart === next.quietEnd) return;
    queue.current = queue.current.then(() => save(next));
  };

  const kinds: [Kind, string][] = [
    ['approvals', t('Approvals waiting for you')],
    ['reviews', t('Publications waiting for review')],
    ['failures', t('Publications that failed')],
    ['videoReady', t('Videos that are ready')],
    ['videos', t('Videos that failed')],
    ...(canUse('lari.channels.manage') ? [['spend', t('WhatsApp spend near the limit')] as [Kind, string]] : []),
    ['digest', t('Summary of the day')],
  ];
  const sameHours = draft.quietHours && draft.quietStart === draft.quietEnd;
  const toggle = (label: string, checked: boolean, onChange: (checked: boolean) => void) => (
    <label className="whatsapp-link__choice" key={label}>
      <span>{label}</span>
      <Switch checked={checked} onChange={onChange} aria-label={label} />
    </label>
  );

  return (
    <fieldset className="whatsapp-link whatsapp-link__notices">
      <legend>{t('On WhatsApp')}</legend>
      <p>{t('A notice only reaches you within 24 hours of your last message. Write to Lari to receive the ones that are waiting; they are kept for 3 days.')}</p>
      {kinds.map(([kind, label]) => toggle(label, draft[kind], (on) => change({ [kind]: on })))}
      {toggle(t('Quiet hours'), draft.quietHours, (on) => change({ quietHours: on }))}
      {draft.quietHours && (
        <div className="whatsapp-link__hours">
          <span>{t('No notices from')}</span>
          <Select aria-label={t('Quiet hours start')} options={HOURS} value={draft.quietStart} onChange={(hour) => change({ quietStart: hour })} />
          <span>{t('until')}</span>
          <Select aria-label={t('Quiet hours end')} options={HOURS} value={draft.quietEnd} onChange={(hour) => change({ quietEnd: hour })} />
          <span>({zoneNameInSentence(draft.timeZone)})</span>
        </div>
      )}
      {sameHours && <Alert type="warning" showIcon role="status" title={t('Choose different start and end times.')} />}
      {result === 'error' && <Alert type="error" showIcon role="alert" title={t('Could not save your choices. Try again.')} />}
      {result === 'saved' && <Alert type="success" showIcon role="status" title={t('Your notice choices were saved.')} />}
    </fieldset>
  );
}
