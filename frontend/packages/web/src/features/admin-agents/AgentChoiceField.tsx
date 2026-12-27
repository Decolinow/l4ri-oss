import type { ReactNode } from 'react';
import { LariFormField } from '../../design-system/components/LariForm';
import { LariMultiSelect } from '../../design-system/components/LariMultiSelect';
import { AgentNameList } from './AgentNameList';
import { t } from '../../i18n';

/**
 * A searchable multi-select with a regular field label (the shared choice group draws a bold one), so every group of
 * the agent editor reads like the other fields. Values are matched without regard to case, like the group it replaces,
 * and `onChange` reports one change at a time.
 */
export function AgentChoiceField({
  label,
  values,
  labels,
  selected,
  onChange,
  hint,
  placeholder,
  ariaLabel,
  showCount = false,
  reviewSelected = false,
}: {
  label: ReactNode;
  values: string[];
  labels?: Record<string, string>;
  selected: string[];
  onChange: (value: string, checked: boolean) => void;
  hint?: ReactNode;
  placeholder?: string;
  /** The accessible name of the control (the label may be rich content). */
  ariaLabel: string;
  /** Starts the hint with "N of M selected", so a long list is judged by its count and not by scrolling the control. */
  showCount?: boolean;
  /** Lists the selection under the control as chips: the first few, "+N more", and a searchable list capped in height. */
  reviewSelected?: boolean;
}) {
  const selectedValues = values.filter((value) => selected.some((item) => item.toLowerCase() === value.toLowerCase()));
  const fieldHint = showCount ? (
    <>
      <strong className="agent-choice__count">{t('{selected} of {total} selected.', { selected: selectedValues.length, total: values.length })}</strong>
      {hint ? <> {hint}</> : null}
    </>
  ) : hint;
  return (
    <>
      <LariFormField label={label} hint={fieldHint}>
        <LariMultiSelect
          aria-label={ariaLabel}
          placeholder={placeholder ?? t('Select {name}', { name: ariaLabel.toLowerCase() })}
          options={values.map((value) => ({
            value,
            label: labels?.[value] || value,
            searchText: `${value} ${labels?.[value] || ''}`,
          }))}
          value={selectedValues}
          onChange={(nextValues) => {
            const next = new Set(nextValues.map((value) => value.toLowerCase()));
            values.forEach((value) => {
              const wasSelected = selectedValues.some((item) => item.toLowerCase() === value.toLowerCase());
              const isSelected = next.has(value.toLowerCase());
              if (wasSelected !== isSelected) onChange(value, isSelected);
            });
          }}
        />
      </LariFormField>
      {reviewSelected && selectedValues.length > 0 && (
        <div className="agent-choice__selected">
          <AgentNameList items={selectedValues} noun={t('selected {name}', { name: ariaLabel.toLowerCase() })} />
        </div>
      )}
    </>
  );
}
