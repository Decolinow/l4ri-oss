import { Checkbox, Flex, Typography } from 'antd';
import { LariDensity } from '../theme/LariDensity';
import { LariMultiSelect } from './LariMultiSelect';
import { t } from '../../i18n';

export interface LariChoiceGroupProps {
  label: string;
  values: string[];
  selected: string[];
  labels?: Record<string, string>;
  /** Tighter spacing, and 32 px controls for the searchable variant. */
  compact?: boolean;
  disabled?: boolean;
  searchable?: boolean;
  onChange: (value: string, checked: boolean) => void;
}

/**
 * Non-searchable branch wraps antd Checkbox.Group; searchable
 * branch reuses LariMultiSelect. Checkbox.Group's onChange gives
 * the full next array of checked values, so it's diffed against `selected`
 * to preserve the original per-item `onChange(value, checked)` contract.
 */
export function LariChoiceGroup({
  label,
  values,
  selected,
  labels,
  compact = false,
  disabled = false,
  searchable = false,
  onChange,
}: LariChoiceGroupProps) {
  const gap = compact ? 4 : 'small';
  const groupClass = compact ? 'lari-choice-group lari-choice-group--compact' : 'lari-choice-group';
  const selectedValues = values.filter((value) => selected.some((item) => item.toLowerCase() === value.toLowerCase()));

  if (searchable) {
    return (
      <Flex vertical gap={gap} className={groupClass}>
        <Typography.Text strong>{label}</Typography.Text>
        <LariDensity density={compact ? 'compact' : 'comfortable'}>
        <LariMultiSelect
          disabled={disabled}
          aria-label={label}
          placeholder={t('Select {label}', { label: label.toLowerCase() })}
          searchPlaceholder={t('Search {label}', { label: label.toLowerCase() })}
          options={values.map((value) => ({
            value,
            label: (labels?.[value] || value).replace('lari.', ''),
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
        </LariDensity>
      </Flex>
    );
  }

  return (
    <Flex vertical gap={gap} className={groupClass}>
      <Typography.Text strong>{label}</Typography.Text>
      <Checkbox.Group
        disabled={disabled}
        value={selectedValues}
        onChange={(nextValues) => {
          const next = new Set((nextValues as string[]).map((value) => value.toLowerCase()));
          values.forEach((value) => {
            const wasSelected = selectedValues.some((item) => item.toLowerCase() === value.toLowerCase());
            const isSelected = next.has(value.toLowerCase());
            if (wasSelected !== isSelected) onChange(value, isSelected);
          });
        }}
        options={values.map((value) => ({
          value,
          label: (labels?.[value] || value).replace('lari.', ''),
        }))}
      />
    </Flex>
  );
}
