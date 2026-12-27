import React, { useState } from 'react';
import { Button, Card, Flex, Progress, Select, Typography } from 'antd';
import {
  LariFormField as FormField,
  LariFormGrid as FormGrid,
  LariFormNumber as FormNumber,
} from '../../design-system/components/LariForm';
import { LariAlert } from '../../design-system/components/LariAlert';
import { LariDecimalInput } from '../../design-system/components/LariDecimalInput';
import { LariSaveBar, type LariSaveBarProps } from '../../design-system/components/LariSaveBar';
import { LariSettingToggle } from '../../design-system/components/LariSettingToggle';
import { useLariConfirm } from '../../design-system/hooks';
import { useApiRequest } from '../../hooks/useApiRequest';
import { formatDisplayDate } from '../../utils/formatting';
import { t } from '../../i18n';
import { toolDisplay } from '../../utils/toolName';
import type { WhatsAppApprovalChoice, WhatsAppRulesBody, WhatsAppRulesView } from './types';

const RULES_PATH = '/api/admin/channels/whatsapp/rules';

export interface RulesTabProps {
  view: WhatsAppRulesView;
  onSaved: (view: WhatsAppRulesView) => void;
  onNotice: (message: string) => void;
  onError: (message: string | null) => void;
}

/** Each tab edits its own fields and sends the whole set back. */
function useRulesDraft({ view, onSaved, onNotice, onError }: RulesTabProps) {
  const requestJson = useApiRequest();
  // Only what was changed here is kept, so a save made in another tab is neither shown as pending nor undone.
  const [changes, setChanges] = useState<Partial<WhatsAppRulesBody>>({});
  const [saving, setSaving] = useState(false);
  const draft: WhatsAppRulesBody = { ...view.rules, ...changes };
  const set = (patch: Partial<WhatsAppRulesBody>) => setChanges((current) => ({ ...current, ...patch }));
  const discard = () => setChanges({});
  const dirty = (Object.keys(changes) as (keyof WhatsAppRulesBody)[]).some((key) => (key === 'toolChoices'
    ? view.tools.some((tool) => !tool.locked && (draft.toolChoices[tool.toolName] ?? tool.choice) !== tool.choice)
    : draft[key] !== view.rules[key]));
  const save = async () => {
    setSaving(true);
    onError(null);
    try {
      const locked = new Set(view.tools.filter((tool) => tool.locked).map((tool) => tool.toolName));
      const saved = await requestJson(RULES_PATH, {
        method: 'PUT',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({
          ...draft,
          toolChoices: Object.fromEntries(Object.entries(draft.toolChoices).filter(([name]) => !locked.has(name))),
        }),
      }) as WhatsAppRulesView;
      onSaved(saved);
      setChanges({});
      onNotice(t('Saved.'));
    } catch (error) {
      onError(error instanceof Error ? error.message : t('Failed to save.'));
    } finally {
      setSaving(false);
    }
  };
  return { draft, set, save, saving, dirty, discard };
}

function RulesSaveBar({ view, ...bar }: LariSaveBarProps & { view: WhatsAppRulesView }) {
  return (
    <>
      {view.updatedAt && (
        <Typography.Text type="secondary">{t('Last changed on {date}', { date: formatDisplayDate(view.updatedAt) })}</Typography.Text>
      )}
      <LariSaveBar {...bar} />
    </>
  );
}

/** Higher asks for more before an action runs. */
const STRICTNESS: Record<WhatsAppApprovalChoice, number> = { low: 1, medium: 2, console: 3 };

/** The host's registered name of the tool, else the server's text translated. */
const actionName = (tool: WhatsAppRulesView['tools'][number]) => {
  const display = toolDisplay(tool.toolName);
  return display.isFriendly ? display.label : t(tool.label);
};

export function ApprovalsTab({ onNavigate, ...props }: RulesTabProps & { onNavigate?: (path: string) => void }) {
  const { draft, set, save, saving, dirty, discard } = useRulesDraft(props);
  const { view } = props;
  const { confirm } = useLariConfirm();

  const saveWithConfirmation = async () => {
    const looser = (draft.approvalsEnabled && !view.rules.approvalsEnabled)
      || view.tools.some((tool) => !tool.locked
        && STRICTNESS[draft.toolChoices[tool.toolName] ?? tool.choice] < STRICTNESS[tool.choice]);
    if (looser && !(await confirm(t('This makes approving actions on WhatsApp easier than today. Save anyway?'), { confirmLabel: t('Save') }))) return;
    await save();
  };

  return (
    <Flex vertical gap="middle">
      <LariAlert tone="note">{t('Publications are approved only on the review screen. WhatsApp tells you and takes you there.')}</LariAlert>
      <LariSettingToggle
        title={t('Approve on WhatsApp')}
        description={t('When off, every approval is made in the console.')}
        checked={draft.approvalsEnabled}
        onChange={(approvalsEnabled) => set({ approvalsEnabled })}
      />
      <FormGrid columns={2}>
        <FormField label={t('Minutes to answer')} hint={t('Never longer than the time the console allows.')}>
          <FormNumber
            aria-label={t('Minutes to answer')}
            min={1}
            max={1440}
            value={draft.replyWindowMinutes}
            onChange={(value) => value !== null && set({ replyWindowMinutes: value })}
          />
        </FormField>
      </FormGrid>
      <Card title={t('Actions')}>
        <Flex vertical gap="middle">
          {view.tools.length === 0 && (
            <Typography.Text type="secondary">{t('No action can be approved on WhatsApp in this installation.')}</Typography.Text>
          )}
          {view.tools.map((tool) => (
            <FormField
              key={tool.toolName}
              label={actionName(tool)}
              hint={tool.locked ? t('High risk or not classified by the server: only in the console.') : undefined}
            >
              <Select
                aria-label={actionName(tool)}
                className="lari-u-width-100-percent"
                disabled={tool.locked}
                value={tool.locked ? 'console' : draft.toolChoices[tool.toolName] ?? tool.choice}
                onChange={(choice) => set({ toolChoices: { ...draft.toolChoices, [tool.toolName]: choice } })}
                options={[
                  { value: 'low', label: t('With a button') },
                  { value: 'medium', label: t('With a button and the authenticator') },
                  { value: 'console', label: t('Only in the console') },
                ]}
              />
            </FormField>
          ))}
        </Flex>
      </Card>
      <RulesSaveBar view={view} dirty={dirty} saving={saving} onSave={() => void saveWithConfirmation()} onDiscard={discard} />
      {onNavigate && <div><Button onClick={() => onNavigate('/approvals')}>{t('Open approvals')}</Button></div>}
    </Flex>
  );
}

const hours = () => Array.from({ length: 24 }, (_, hour) => ({ value: hour, label: `${String(hour).padStart(2, '0')}:00` }));

export function NoticesTab(props: RulesTabProps) {
  const { draft, set, save, saving, dirty, discard } = useRulesDraft(props);
  const events = [
    { key: 'notifyApprovals', title: t('Approval waiting'), description: t('Someone has to approve or refuse an action.') },
    { key: 'notifyReviews', title: t('Publication waiting for review'), description: t('WhatsApp only takes you to the review screen.') },
    { key: 'notifySpend', title: t('Spend near the ceiling'), description: t('The warning share of the monthly ceiling was reached.') },
    { key: 'notifyVideoFailures', title: t('Video failed'), description: t('A video could not be made.') },
    { key: 'notifyPublishFailures', title: t('Publication failed'), description: t('A post could not be published.') },
    { key: 'dailySummary', title: t('Summary of the day'), description: t('One message a day, at the hour below.') },
  ] as const;
  const hourField = (label: string, key: 'dailySummaryHour' | 'quietFromHour' | 'quietToHour') => (
    <FormField label={label}>
      <Select aria-label={label} className="lari-u-width-100-percent" value={draft[key]} options={hours()} onChange={(value) => set({ [key]: value })} />
    </FormField>
  );
  return (
    <Flex vertical gap="middle">
      <LariAlert tone="note">
        {t('No paid message is sent: after 24 hours without a message from the person, the notice waits until they write again.')}
      </LariAlert>
      {events.map((event) => (
        <LariSettingToggle
          key={event.key}
          title={event.title}
          description={event.description}
          // A server without the setting sends nothing for it, and nothing means on.
          checked={draft[event.key] ?? event.key === 'notifyPublishFailures'}
          onChange={(checked) => set({ [event.key]: checked })}
        />
      ))}
      <FormGrid columns={2}>
        {hourField(t('Summary at'), 'dailySummaryHour')}
        {hourField(t('No notices from'), 'quietFromHour')}
        {hourField(t('Until'), 'quietToHour')}
      </FormGrid>
      {!props.view.noticesSent && (
        <Typography.Text type="secondary">{t('This installation saves these choices but sends no notices.')}</Typography.Text>
      )}
      <RulesSaveBar view={props.view} dirty={dirty} saving={saving} onSave={() => void save()} onDiscard={discard} />
    </Flex>
  );
}

export const money = (value: number, currency: string) =>
  new Intl.NumberFormat('pt-BR', { style: 'currency', currency }).format(value);

type PriceKey = 'servicePrice' | 'utilityPrice' | 'authenticationPrice' | 'marketingPrice';

export function LimitsTab(props: RulesTabProps) {
  const { draft, set, save, saving, dirty, discard } = useRulesDraft(props);
  const { confirm } = useLariConfirm();
  const { rules, spend } = props.view;

  const saveWithConfirmation = async () => {
    const looser = draft.monthlyCap > rules.monthlyCap
      || draft.messagesPerMinute > rules.messagesPerMinute
      || draft.messagesPerDay > rules.messagesPerDay
      || draft.freeServiceMessages > rules.freeServiceMessages;
    if (looser && !(await confirm(t('This lets the channel send or accept more than today. Save anyway?'), { confirmLabel: t('Save') }))) return;
    await save();
  };

  const whole = (label: string, key: 'warningPercent' | 'freeServiceMessages' | 'messagesPerMinute' | 'messagesPerDay', min: number, max: number) => (
    <FormField label={label}>
      <FormNumber aria-label={label} min={min} max={max} value={draft[key]} onChange={(value) => value !== null && set({ [key]: value })} />
    </FormField>
  );
  const amount = (label: string, key: 'monthlyCap' | PriceKey) => (
    <FormField label={label}>
      <LariDecimalInput
        aria-label={label}
        value={String(draft[key])}
        onValueChange={(value) => value !== '' && set({ [key]: Number(value) })}
      />
    </FormField>
  );

  return (
    <Flex vertical gap="middle">
      <Card title={t('This month')}>
        <Typography.Paragraph>
          {t('Spent {spent} of {cap}', { spent: money(spend.committed, spend.currency), cap: money(spend.cap, spend.currency) })}
        </Typography.Paragraph>
        <Progress percent={spend.cap > 0 ? Math.min(100, Math.round((spend.committed / spend.cap) * 100)) : 100} />
        <Typography.Text type="secondary">
          {t('{used} of {free} free replies used', { used: spend.freeServiceUsed, free: rules.freeServiceMessages })}
        </Typography.Text>
      </Card>
      <FormGrid columns={2}>
        {amount(t('Monthly ceiling (R$)'), 'monthlyCap')}
        {whole(t('Warn at (%)'), 'warningPercent', 1, 100)}
        {whole(t('Free replies a month'), 'freeServiceMessages', 0, 100000)}
        {whole(t('Messages per minute, each number'), 'messagesPerMinute', 1, 1000)}
        {whole(t('Messages per day, each number'), 'messagesPerDay', 1, 100000)}
      </FormGrid>
      <details>
        <summary>{t("Meta's prices (advanced)")}</summary>
        <FormGrid columns={2}>
          {amount(t('Price of a paid reply (R$)'), 'servicePrice')}
          {amount(t('Price of a utility message template (R$)'), 'utilityPrice')}
          {amount(t('Price of an authentication message template (R$)'), 'authenticationPrice')}
          {amount(t('Price of a marketing message template (R$)'), 'marketingPrice')}
        </FormGrid>
        <Typography.Text type="secondary">{t("The prices are estimates: check them against Meta's price list.")}</Typography.Text>
      </details>
      <RulesSaveBar view={props.view} dirty={dirty} saving={saving} onSave={() => void saveWithConfirmation()} onDiscard={discard} />
    </Flex>
  );
}
