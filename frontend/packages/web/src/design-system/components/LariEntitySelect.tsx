import type { ReactNode } from 'react';
import { Select } from 'antd';
import type { SelectProps } from 'antd/es/select';
import { t } from '../../i18n';

/**
 * Thin antd Select wrapper, preserving EntitySelect's original
 * prop contract exactly (including the native change-event onChange shape)
 * so its ~6 existing call sites keep working unmodified.
 */
export interface LariEntitySelectProps<T> extends Omit<SelectProps, 'onChange' | 'options' | 'value' | 'children' | 'style'> {
  items: T[];
  getKey: (item: T) => string;
  getLabel: (item: T) => ReactNode;
  includeAll?: boolean;
  allLabel?: ReactNode;
  placeholder?: ReactNode;
  emptyLabel?: ReactNode;
  disableWhenEmpty?: boolean;
  value?: string;
  onChange?: (event: { target: { value: string } }) => void;
  'aria-label'?: string;
  /**
   * Accepted for API compatibility with the native <select> this replaces
   * (some call sites pass `required` for native HTML5 validation). The
   * wrapper exposes it as `aria-required`; submit-time validation remains
   * the responsibility of the owning form or action.
   */
  required?: boolean;
}

export function LariEntitySelect<T>({
  items,
  getKey,
  getLabel,
  includeAll = false,
  allLabel = t('All'),
  placeholder = t('Select an option'),
  emptyLabel = t('No options available'),
  disableWhenEmpty = true,
  value,
  onChange,
  disabled,
  required,
  className,
  allowClear,
  ...props
}: LariEntitySelectProps<T>) {
  const entityOptions = items.map((item) => ({ value: getKey(item), label: getLabel(item) }));
  const hasOptions = entityOptions.length > 0;
  const options = hasOptions
    ? includeAll
      ? [{ value: '', label: allLabel }, ...entityOptions]
      : entityOptions
    : [];

  return (
    <Select
      {...props}
      className={['lari-form-control--full-width', className].filter(Boolean).join(' ')}
      virtual={false}
      aria-required={required}
      value={value === undefined ? (includeAll ? '' : undefined) : value === '' && !includeAll ? undefined : value}
      disabled={disabled || (disableWhenEmpty && !hasOptions)}
      placeholder={hasOptions ? (includeAll ? undefined : placeholder) : emptyLabel}
      allowClear={allowClear ?? (hasOptions && !includeAll)}
      options={options}
      onChange={onChange ? (nextValue) => onChange({ target: { value: String(nextValue ?? '') } }) : undefined}
    />
  );
}
