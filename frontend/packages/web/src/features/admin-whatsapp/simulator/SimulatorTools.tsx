import React from 'react';
import { Button, Select, Typography } from 'antd';
import { t, msg } from '../../../i18n';
import { KNOWN_TEMPLATES, templateLabel, type SimulatedTemplate, type SimulatorState } from './simulatorModel';

export interface SimulatorCommand {
  name: string;
  /** Sends as the selected phone. */
  needsPhone?: boolean;
  amount?: number;
  label: string;
  done: string;
}

export const SIMULATOR_COMMANDS: readonly SimulatorCommand[] = [
  { name: 'advanceClock', amount: 25, label: msg('Move the clock forward 25 h'), done: msg('The 24-hour window of every phone is now closed.') },
  { name: 'repeat', label: msg('Repeat the last webhook'), done: msg('Sent again with the same message id. Lari should ignore it.') },
  { name: 'stale', needsPhone: true, label: msg('Send an old message (2 h)'), done: msg('Old message sent. It cannot decide an approval.') },
  { name: 'badSignature', needsPhone: true, label: msg('Send with a wrong signature'), done: msg('Message sent with a wrong signature. Lari should refuse it.') },
  { name: 'unknownNumber', label: msg('Write from an unknown number'), done: msg('Message sent. Lari should stay silent and count it.') },
  { name: 'burst', needsPhone: true, amount: 50, label: msg('Burst of 50 messages'), done: msg('50 messages sent.') },
  { name: 'quoteOther', needsPhone: true, label: msg('Reply quoting another message'), done: msg('Reply sent quoting a message that does not exist.') },
  { name: 'failNext', label: msg('Make the next send fail'), done: msg('The next message from Lari will fail.') },
  { name: 'outOfOrder', label: msg('Delivery statuses out of order'), done: msg('Delivery order changed.') },
];

const TEMPLATE_STATUSES: ReadonlyArray<{ value: string; label: string }> = [
  { value: 'APPROVED', label: msg('Approved') },
  { value: 'PENDING', label: msg('In Meta review') },
  { value: 'REJECTED', label: msg('Rejected') },
];

const MEDIA: ReadonlyArray<{ kind: string; label: string }> = [
  { kind: 'audio', label: msg('Send sample audio') },
  { kind: 'image', label: msg('Send sample image') },
  { kind: 'document', label: msg('Send sample document') },
];

export function SimulatorTools({
  state,
  hasPhone,
  busy,
  onMedia,
  onCommand,
  onTemplate,
}: {
  state: SimulatorState;
  hasPhone: boolean;
  busy: boolean;
  onMedia: (kind: string) => void;
  onCommand: (command: SimulatorCommand) => void;
  onTemplate: (template: SimulatedTemplate) => void;
}) {
  const names = [...new Set([...KNOWN_TEMPLATES.map((template) => template.name), ...state.templates.map((template) => template.name)])];
  const delivered = Object.values(state.spend.delivered).reduce((sum, count) => sum + count, 0);
  const money = new Intl.NumberFormat('pt-BR', { style: 'currency', currency: 'BRL' }).format(state.spend.totalBrl);

  return (
    <div className="lari-wasim__tools">
      <section aria-label={t('Attachments')}>
        <Typography.Title level={5}>{t('Attachments')}</Typography.Title>
        {MEDIA.map((media) => (
          <Button key={media.kind} block disabled={busy || !hasPhone} onClick={() => onMedia(media.kind)}>{t(media.label)}</Button>
        ))}
      </section>
      <section aria-label={t('Tests and attacks')}>
        <Typography.Title level={5}>{t('Tests and attacks')}</Typography.Title>
        {SIMULATOR_COMMANDS.map((command) => (
          <Button key={command.name} block disabled={busy || (command.needsPhone && !hasPhone)} onClick={() => onCommand(command)}>
            {t(command.label)}
          </Button>
        ))}
      </section>
      <section aria-label={t('Message templates')}>
        <Typography.Title level={5}>{t('Message templates')}</Typography.Title>
        {names.map((name) => {
          const current = state.templates.find((template) => template.name === name);
          return (
            <label key={name} className="lari-wasim__template">
              <span>{templateLabel(name)}</span>
              <Select
                aria-label={templateLabel(name)}
                value={current?.status}
                placeholder={t('Not registered')}
                disabled={busy}
                options={TEMPLATE_STATUSES.map((status) => ({ value: status.value, label: t(status.label) }))}
                onChange={(status: string) => onTemplate({ name, status, category: current?.category ?? 'utility' })}
              />
            </label>
          );
        })}
      </section>
      <section aria-label={t('Simulated spend')}>
        <Typography.Title level={5}>{t('Simulated spend')}</Typography.Title>
        <Typography.Text>
          {t('{cost} this month · {delivered} delivered · {free} free', { cost: money, delivered, free: state.spend.freeServiceUsed })}
        </Typography.Text>
      </section>
    </div>
  );
}
