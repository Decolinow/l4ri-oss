import {
  LariFormField as FormField,
  LariFormGrid as FormGrid,
  LariFormSection as FormSection,
} from '../../design-system/components/LariForm';
import { LariSettingToggle as SettingToggle } from '../../design-system/components';
import { t } from '../../i18n';
import type { AgentMemoryDraft } from './agentMemory';
import { LariNumberInput } from '../../design-system/components/LariNumberInput';

/** The memory of one agent: the organization's default, or its own automatic recall. */
export function AgentMemorySettings({
  draft,
  onChange,
  boundToRules,
}: {
  draft: AgentMemoryDraft;
  onChange: (patch: Partial<AgentMemoryDraft>) => void;
  /** A memory rule chosen above wins over these settings. */
  boundToRules: boolean;
}) {
  const locked = !draft.own || boundToRules;
  return (
    <FormSection
      title={t('Automatic memory')}
      description={boundToRules
        ? t('The memory rule chosen above decides this agent. Choose the organization default there to set it here.')
        : t('What the agent remembers on its own before it answers.')}
    >
      <SettingToggle
        title={t("Use the organization's default")}
        description={t('Turn this off to give this agent its own settings.')}
        checked={!draft.own}
        disabled={boundToRules}
        onChange={(useDefault) => onChange({ own: !useDefault })}
      />
      <SettingToggle
        title={t('Add memories automatically')}
        description={t('The most relevant memories go into the conversation without the agent asking for them.')}
        checked={draft.autoInject}
        disabled={locked}
        onChange={(autoInject) => onChange({ autoInject })}
      />
      {draft.retentionDays !== undefined && (
        <FormField label={t('Days to keep a memory')} hint={t("Empty follows the organization's rule.")}>
          <LariNumberInput
            aria-label={t('Days to keep a memory')}
            value={draft.retentionDays}
            onChange={(retentionDays) => onChange({ retentionDays })}
          />
        </FormField>
      )}
      <FormGrid columns={3}>
        <FormField label={t('Minimum score')} hint={t('0 to 1. Empty adds whatever the search finds.')}>
          <LariNumberInput
            aria-label={t('Minimum score')}
            className="lari-u-width-100-percent"
            step={0.05}
            disabled={locked}
            value={draft.minScore}
            onChange={(minScore) => onChange({ minScore })}
          />
        </FormField>
        <FormField label={t('Memories per search')} hint={t('1 to 20')}>
          <LariNumberInput
            aria-label={t('Memories per search')}
            className="lari-u-width-100-percent"
            disabled={locked}
            value={draft.finalTopK}
            onChange={(finalTopK) => onChange({ finalTopK })}
          />
        </FormField>
        <FormField label={t('Weight of importance')} hint={t('0 ignores importance, 1 weighs it the most.')}>
          <LariNumberInput
            aria-label={t('Weight of importance')}
            className="lari-u-width-100-percent"
            step={0.1}
            disabled={locked}
            value={draft.importanceWeight}
            onChange={(importanceWeight) => onChange({ importanceWeight })}
          />
        </FormField>
      </FormGrid>
    </FormSection>
  );
}
