import React, { useMemo, useState } from 'react';
import { Flex, Input, Select, Typography } from 'antd';
import { t } from '../../i18n';

const CUSTOM_VALUE = '__lari-custom-value__';

export interface LariComboOption {
  value: string;
  label?: string;
  title?: string;
}

export interface LariComboSelectProps {
  value: string;
  onChange: (value: string) => void;
  /** The known values. Empty (or `loading`) means the list is not known: the control falls back to free text. */
  options: LariComboOption[];
  /** Offers a "custom value" entry and keeps a stored value outside the list. Default true. */
  allowCustom?: boolean;
  /** Label of the custom entry, for example "Custom model id…". */
  customLabel?: string;
  customPlaceholder?: string;
  /** Accessible name of the custom text field; defaults to the control name followed by "(custom)". */
  customAriaLabel?: string;
  /** Shown under the free-text fallback when there are no options. */
  emptyHint?: string;
  loading?: boolean;
  disabled?: boolean;
  allowClear?: boolean;
  required?: boolean;
  placeholder?: string;
  status?: 'error' | 'warning';
  autoFocus?: boolean;
  id?: string;
  'aria-label'?: string;
}

/**
 * A value chosen from the options the system knows (a model id, an API version, a region...) with room for a value it
 * does not: the last entry opens a text field, and a stored value that is not on the list opens it already filled in.
 * Without options it is a plain text field with a hint, so a form never blocks on a catalog that cannot be read.
 */
export function LariComboSelect({
  value,
  onChange,
  options,
  allowCustom = true,
  customLabel = t('Custom value…'),
  customPlaceholder = t('Enter a value'),
  customAriaLabel,
  emptyHint,
  loading,
  disabled,
  allowClear,
  required,
  placeholder,
  status,
  autoFocus,
  id,
  'aria-label': ariaLabel,
}: LariComboSelectProps) {
  const [customRequested, setCustomRequested] = useState(false);
  const known = options.some((option) => option.value === value);
  const customMode = customRequested || (allowCustom && Boolean(value) && !known && options.length > 0);
  const selectOptions = useMemo(() => [
    ...options.map((option) => ({ value: option.value, label: option.label ?? option.value, title: option.title })),
    ...(allowCustom ? [{ value: CUSTOM_VALUE, label: customLabel }] : []),
  ], [options, allowCustom, customLabel]);

  if (loading) {
    return <Select id={id} aria-label={ariaLabel} loading disabled placeholder={t('Loading…')} className="lari-u-width-100-percent" />;
  }

  if (options.length === 0) {
    return (
      <Flex vertical gap="small">
        <Input
          id={id}
          aria-label={ariaLabel}
          value={value}
          status={status}
          placeholder={placeholder ?? customPlaceholder}
          disabled={disabled}
          required={required}
          autoFocus={autoFocus}
          allowClear={allowClear}
          onChange={(event) => onChange(event.target.value)}
        />
        {emptyHint && <Typography.Text type="secondary">{emptyHint}</Typography.Text>}
      </Flex>
    );
  }

  return (
    <Flex vertical gap="small">
      <Select
        id={id}
        aria-label={ariaLabel}
        showSearch={{ optionFilterProp: 'label' }}
        allowClear={allowClear}
        className="lari-u-width-100-percent"
        placeholder={placeholder}
        disabled={disabled}
        status={status}
        autoFocus={autoFocus}
        options={selectOptions}
        virtual={selectOptions.length > 100}
        value={customMode ? CUSTOM_VALUE : (value || undefined)}
        onChange={(next) => {
          if (next === CUSTOM_VALUE) {
            setCustomRequested(true);
            return;
          }
          setCustomRequested(false);
          onChange(next ?? '');
        }}
        onClear={() => {
          setCustomRequested(false);
          onChange('');
        }}
      />
      {customMode && (
        <Input
          aria-label={customAriaLabel ?? (ariaLabel ? t('{label} (custom)', { label: ariaLabel }) : t('Custom value'))}
          value={value}
          status={status}
          placeholder={customPlaceholder}
          disabled={disabled}
          onChange={(event) => onChange(event.target.value)}
        />
      )}
    </Flex>
  );
}
