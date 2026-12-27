import { InputNumber } from 'antd';
import type { InputNumberProps } from 'antd';
import { useLariLocale } from '../theme/lariLocaleContext';
import { decimalSeparatorFor, parseNumberText } from '../../utils/decimalInput';

/**
 * antd's number field in the tenant locale. The library's own parser drops a comma, so "0,50" typed in pt-BR was saved as 50;
 * every number field goes through this component instead of the library's. `value` and `onChange` are numbers (or canonical
 * "." strings with `stringMode`), whatever is shown.
 */
export function LariNumberInput<T extends number | string = number>(props: InputNumberProps<T>) {
  const { locale } = useLariLocale();
  return (
    <InputNumber<T>
      decimalSeparator={decimalSeparatorFor(locale)}
      parser={((typed: string | undefined) => parseNumberText(typed ?? '', locale)) as unknown as InputNumberProps<T>['parser']}
      {...props}
    />
  );
}

export interface LariAmountInputProps extends Omit<InputNumberProps<string>, 'value' | 'onChange' | 'stringMode'> {
  /** Canonical decimal string with "." ("0.5"), or an empty string. */
  value: string;
  /** Receives the canonical string, or an empty string when the field is cleared. */
  onValueChange: (canonical: string) => void;
}

/** An amount of money (or any decimal) that a form keeps as text: full width, without step buttons. */
export function LariAmountInput({ value, onValueChange, className, ...props }: LariAmountInputProps) {
  return (
    <LariNumberInput<string>
      controls={false}
      {...props}
      className={['lari-form-control lari-form-control--full-width', className].filter(Boolean).join(' ')}
      stringMode
      value={value === '' ? null : value}
      onChange={(next) => onValueChange(next === null || next === undefined ? '' : String(next))}
    />
  );
}
