import type { ReactNode } from 'react';
import { Select } from 'antd';
import type { DefaultOptionType } from 'antd/es/select';
import { t } from '../../i18n';

export interface LariMultiSelectOption {
  value: string;
  label: ReactNode;
  key?: string;
  searchText?: string;
  disabled?: boolean;
}

export interface LariMultiSelectProps {
  options: LariMultiSelectOption[];
  value: string[];
  onChange: (value: string[]) => void;
  placeholder?: ReactNode;
  searchPlaceholder?: string;
  emptyLabel?: ReactNode;
  allowCustomValues?: boolean;
  disabled?: boolean;
  className?: string;
  /** `responsive` (default) folds the tags that do not fit into a `+ N ...` chip; a number caps the visible tags. */
  maxTagCount?: 'responsive' | number;
  'aria-label'?: string;
  'aria-labelledby'?: string;
  id?: string;
}

/**
 * Wraps antd Select in multiple/tags mode. `onChange` already
 * matches antd's own multi-select signature (an array of selected values),
 * so no event-shape adapter is needed here, unlike FormSelect/EntitySelect.
 * `allowCustomValues` maps to antd's `mode="tags"` (vs `"multiple"`), which
 * natively supports typed-in values not present in `options`.
 */
export function LariMultiSelect({
  options,
  value,
  onChange,
  placeholder = t('Select options'),
  emptyLabel = t('No options found'),
  allowCustomValues = false,
  disabled = false,
  className,
  maxTagCount = 'responsive',
  'aria-label': ariaLabel,
  'aria-labelledby': ariaLabelledBy,
  id,
}: LariMultiSelectProps) {
  const antOptions: DefaultOptionType[] = options.map((option) => ({
    value: option.value,
    label: option.label,
    disabled: option.disabled,
    // carried through so filterOption below can search it
    searchText: option.searchText,
  }));

  return (
    <Select
      id={id}
      className={['lari-form-control lari-form-control--full-width lari-multi-select', className].filter(Boolean).join(' ')}
      mode={allowCustomValues ? 'tags' : 'multiple'}
      virtual={false}
      maxTagCount={maxTagCount}
      aria-label={ariaLabel}
      aria-labelledby={ariaLabelledBy}
      disabled={disabled || (options.length === 0 && !allowCustomValues)}
      placeholder={placeholder}
      notFoundContent={emptyLabel}
      options={antOptions}
      value={value}
      onChange={(nextValue) => onChange(nextValue as string[])}
      showSearch
      optionFilterProp="label"
      filterOption={(input, option) => {
        if (!option) return false;
        const searchText = (option as DefaultOptionType & { searchText?: string }).searchText;
        const haystack = [searchText, typeof option.label === 'string' ? option.label : undefined]
          .filter(Boolean)
          .join(' ')
          .toLowerCase();
        return haystack.includes(input.toLowerCase());
      }}
    />
  );
}
