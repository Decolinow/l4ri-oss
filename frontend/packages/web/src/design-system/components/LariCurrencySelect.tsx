import { Select } from 'antd';
import { t } from '../../i18n';

/** ISO 4217 codes offered for tenant presentation, budgets and price overrides. */
export const LARI_CURRENCY_CODES = ['USD', 'EUR', 'GBP', 'BRL', 'CAD', 'AUD', 'CHF', 'JPY', 'MXN', 'INR', 'CNY'];

export interface LariCurrencySelectProps {
  value: string;
  onChange: (value: string) => void;
  disabled?: boolean;
  allowClear?: boolean;
  placeholder?: string;
  'aria-label'?: string;
  id?: string;
}

/**
 * A currency chosen from the supported ISO codes. A stored code that is not on the list stays selectable, so a value
 * set elsewhere is never silently dropped.
 */
export function LariCurrencySelect({
  value,
  onChange,
  disabled,
  allowClear,
  placeholder = t('Select a currency'),
  'aria-label': ariaLabel = t('Currency'),
  id,
}: LariCurrencySelectProps) {
  const codes = value && !LARI_CURRENCY_CODES.includes(value) ? [value, ...LARI_CURRENCY_CODES] : LARI_CURRENCY_CODES;
  return (
    <Select
      id={id}
      aria-label={ariaLabel}
      showSearch
      virtual={false}
      allowClear={allowClear}
      disabled={disabled}
      placeholder={placeholder}
      className="lari-u-width-100-percent"
      value={value || undefined}
      options={codes.map((code) => ({ value: code, label: code }))}
      onChange={(next) => onChange(next ?? '')}
    />
  );
}
