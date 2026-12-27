import React, { useCallback, useEffect, useRef, useState } from 'react';
import { Button, Input, Select, Typography } from 'antd';
import { LariAlert } from '../../../design-system/components/LariAlert';
import { LariDrawer } from '../../../design-system/components/LariDrawer';
import { LariEmptyState } from '../../../design-system/components/LariEmptyState';
import { LariPageSkeleton } from '../../../design-system/components/LariPageSkeleton';
import { LariStatusTag } from '../../../design-system/components/LariStatusTag';
import { useApiRequest } from '../../../hooks/useApiRequest';
import { msg, t } from '../../../i18n';
import { AdminLoadFailure, useLoadFailure } from '../../admin/loadFailure';
import { NewPhoneDialog, type NewPhone } from './NewPhoneDialog';
import { SimulatorConversation } from './SimulatorConversation';
import { SimulatorTimeline } from './SimulatorTimeline';
import { SimulatorTools, type SimulatorCommand } from './SimulatorTools';
import {
  SIMULATOR_API,
  suggestedNumber,
  type SimulatedInbound,
  type SimulatedMessage,
  type SimulatedTemplate,
  type SimulatorState,
  type SimulatorStep,
} from './simulatorModel';
import './simulator.css';

/** The API has no stream: the screen asks again, which is how the delivery statuses arrive. */
const REFRESH_MS = 2000;

const post = (body: unknown, method = 'POST'): RequestInit => ({
  method,
  headers: { 'Content-Type': 'application/json' },
  body: JSON.stringify(body),
});

const errorText = (error: unknown): string => (error instanceof Error ? error.message : String(error));

/**
 * The "Simulator" tab of the WhatsApp settings: fake phones that talk to Lari through the real webhook and send path.
 * It takes no properties.
 */
export function WhatsAppSimulatorTab() {
  const requestJson = useApiRequest();
  const loadFailure = useLoadFailure();
  const [state, setState] = useState<SimulatorState | null>(null);
  const [isOff, setIsOff] = useState(false);
  const [phoneId, setPhoneId] = useState<string>();
  const [messages, setMessages] = useState<SimulatedMessage[]>([]);
  const [steps, setSteps] = useState<SimulatorStep[]>([]);
  const [showTimeline, setShowTimeline] = useState(false);
  const [showTools, setShowTools] = useState(false);
  const [adding, setAdding] = useState(false);
  const [draft, setDraft] = useState('');
  const [busy, setBusy] = useState(false);
  const [notice, setNotice] = useState<string | null>(null);
  const [error, setError] = useState<string | null>(null);
  const selected = useRef<string | undefined>(undefined);

  const phone = state?.phones.find((candidate) => candidate.id === phoneId) ?? state?.phones[0];
  selected.current = phone?.id;

  const refresh = useCallback(async () => {
    const next = (await requestJson(`${SIMULATOR_API}/state`)) as SimulatorState;
    setState({ ...next, phones: next.phones ?? [], templates: next.templates ?? [] });
    const id = selected.current ?? next.phones?.[0]?.id;
    if (id) {
      const list = await requestJson(`${SIMULATOR_API}/phones/${encodeURIComponent(id)}/messages`);
      // The person may have switched phones while the answer was on its way.
      if (!selected.current || selected.current === id) setMessages(Array.isArray(list) ? list : []);
    }
    if (showTimeline) {
      const timeline = await requestJson(`${SIMULATOR_API}/timeline`);
      setSteps(Array.isArray(timeline) ? timeline : []);
    }
  }, [requestJson, showTimeline]);

  const failed = useCallback((cause: unknown) => {
    if ((cause as { status?: number })?.status === 404) setIsOff(true);
    else loadFailure.fail(cause);
  }, [loadFailure.fail]);

  useEffect(() => {
    refresh().catch(failed);
    const timer = window.setInterval(() => {
      // A missed refresh is repeated by the next one.
      if (!document.hidden) refresh().catch(() => undefined);
    }, REFRESH_MS);
    return () => window.clearInterval(timer);
  }, [refresh, failed, phone?.id, loadFailure.attempt]);

  /** Runs one action of the person, then shows what changed. */
  const act = async (action: () => Promise<unknown>, done?: string) => {
    setBusy(true);
    setError(null);
    setNotice(null);
    try {
      await action();
      if (done) setNotice(done);
      await refresh();
    } catch (cause) {
      setError(errorText(cause));
    } finally {
      setBusy(false);
    }
  };

  const send = (inbound: SimulatedInbound) => act(() => requestJson(`${SIMULATOR_API}/inbound`, post(inbound)));

  const write = () => {
    const text = draft.trim();
    if (!phone || !text) return;
    setDraft('');
    void send({ phoneId: phone.id, kind: 'text', text });
  };

  const command = (item: SimulatorCommand) => {
    setShowTools(false);
    void act(
      () => requestJson(`${SIMULATOR_API}/commands`, post({ name: item.name, phoneId: phone?.id, amount: item.amount })),
      t(item.done),
    );
  };

  const media = (kind: string) => {
    setShowTools(false);
    if (phone) void send({ phoneId: phone.id, kind });
  };

  const setTemplate = (template: SimulatedTemplate) =>
    void act(() => requestJson(`${SIMULATOR_API}/templates`, post(template, 'PUT')));

  const create = (next: NewPhone) =>
    void act(async () => {
      const created = (await requestJson(`${SIMULATOR_API}/phones`, post(next))) as { id: string };
      selected.current = created.id;
      setPhoneId(created.id);
      setMessages([]);
      setAdding(false);
    });

  if (isOff) {
    return (
      <LariEmptyState
        title={t('The simulator is off')}
        description={t('It only works while WhatsApp is in simulator mode. Change the mode on the Connection tab.')}
      />
    );
  }
  if (loadFailure.failure) {
    return <AdminLoadFailure error={loadFailure.failure.error} subject={t('the WhatsApp simulator')} onRetry={loadFailure.retry} />;
  }
  if (!state) return <LariPageSkeleton label={t('Loading the WhatsApp simulator')} rows={6} card />;

  return (
    <div className="lari-wasim">
      <header className="lari-wasim__heading">
        <Typography.Title level={4}>{t('WhatsApp simulator')}</Typography.Title>
        <LariStatusTag status="SIMULATED" tone="warning" labels={{ SIMULATED: msg('SIMULATED') }} />
      </header>
      <Typography.Paragraph type="secondary">
        {t('Nothing leaves this server: the phones are fake and Meta is imitated.')}
      </Typography.Paragraph>

      {error && !adding ? <LariAlert onDismiss={() => setError(null)}>{error}</LariAlert> : null}
      {notice ? <LariAlert tone="success" onDismiss={() => setNotice(null)}>{notice}</LariAlert> : null}

      {!phone ? (
        <LariEmptyState
          title={t('No test phone yet')}
          description={t('Create a fake phone to write to Lari as a person would.')}
          action={{ label: t('Create phone'), onClick: () => setAdding(true) }}
        />
      ) : (
        <>
          <div className="lari-wasim__bar">
            <Select
              aria-label={t('Test phone')}
              className="lari-wasim__phone"
              value={phone.id}
              onChange={(id: string) => {
                selected.current = id;
                setPhoneId(id);
                setMessages([]);
              }}
              options={state.phones.map((item) => ({
                value: item.id,
                label: `${item.name} · ${item.onlyBsuid ? t('no number') : item.number}`,
              }))}
            />
            <Button onClick={() => setAdding(true)}>{t('New phone')}</Button>
            <Button onClick={() => setShowTools(true)}>{t('Tools')}</Button>
          </div>

          <SimulatorConversation phoneId={phone.id} messages={messages} busy={busy} onSend={(inbound) => void send(inbound)} />

          <form
            className="lari-wasim__composer"
            onSubmit={(event) => {
              event.preventDefault();
              write();
            }}
          >
            <Input
              aria-label={t('Message')}
              placeholder={t('Write a message')}
              value={draft}
              onChange={(event) => setDraft(event.target.value)}
            />
            <Button type="primary" htmlType="submit" loading={busy} disabled={!draft.trim()}>{t('Send')}</Button>
          </form>
        </>
      )}

      <section className="lari-wasim__history">
        <Button type="link" aria-expanded={showTimeline} onClick={() => setShowTimeline((open) => !open)}>
          {showTimeline ? '▾' : '▸'} {t('Timeline')}
        </Button>
        {showTimeline ? <SimulatorTimeline steps={steps} /> : null}
      </section>

      {showTools ? (
        <LariDrawer title={t('Tools')} width="min(360px, 100vw)" onClose={() => setShowTools(false)}>
          <SimulatorTools
            state={state}
            hasPhone={Boolean(phone)}
            busy={busy}
            onMedia={media}
            onCommand={command}
            onTemplate={setTemplate}
          />
        </LariDrawer>
      ) : null}

      {adding ? (
        <NewPhoneDialog
          suggestion={suggestedNumber(state.phones.length)}
          busy={busy}
          error={error}
          onCreate={create}
          onClose={() => {
            setAdding(false);
            setError(null);
          }}
        />
      ) : null}
    </div>
  );
}
