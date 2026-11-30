import { useEffect, useRef, useState } from 'react';
import { LariFormInput } from './LariForm';
import type { LariFormInputProps } from './LariForm';
import { useLariLocale } from '../theme/lariLocaleContext';
import { decimalFormatHint, formatDecimalText, isDecimalTyping, parseDecimal } from '../../utils/decimalInput';

/** What the field tells its form: `invalid` blocks saving; `message` is the inline error to show (null while a number is still in progress). */
export interface LariDecimalValidity {
  invalid: boolean;
  message: string | null;
}

export interface LariDecimalInputProps extends Omit<LariFormInputProps, 'value' | 'onChange' | 'type' | 'inputMode'> {
  /** Canonical decimal string with "." ("0.5"), or an empty string. */
  value: string;
  /** Receives the canonical string of a complete number, or an empty string when the field is cleared. Never receives "." or "5.". */
  onValueChange: (canonical: string) => void;
  /**
   * Called when the text turns valid or invalid. A form shows `message` as the field error and does not save while `invalid`
   * is true, so a half-typed or ambiguous amount is never sent as 0, NaN or null.
   */
  onInvalidChange?: (validity: LariDecimalValidity) => void;
  /** Accept a leading minus sign (default false). */
  allowNegative?: boolean;
}

const VALID: LariDecimalValidity = { invalid: false, message: null };

/**
 * A decimal field that follows the tenant locale: a person types and sees "0,5" in a locale that writes a comma and "0.5"
 * in one that writes a point, whatever the browser language is (a native number input follows the browser, not the tenant).
 * The other separator groups thousands ("1.500" is 1500 in pt-BR, "1,500" is 1500 in en-US); a group that is not three digits
 * ("1,5" in en-US) or a second decimal separator is an error, not a guess. The value in and out is always canonical ("."),
 * so saving never depends on the display.
 */
export function LariDecimalInput({ value, onValueChange, onInvalidChange, allowNegative = false, onBlur, ...props }: LariDecimalInputProps) {
  const { locale } = useLariLocale();
  const [text, setText] = useState(() => formatDecimalText(value, locale));
  const report = useRef(onInvalidChange);
  report.current = onInvalidChange;
  const options = { allowNegative };

  const validityOf = (typed: string, finished: boolean): LariDecimalValidity => {
    const parsed = parseDecimal(typed, locale, options);
    if (parsed.kind === 'valid' || parsed.kind === 'empty') return VALID;
    if (parsed.kind === 'incomplete' && !finished) return { invalid: true, message: null };
    return { invalid: true, message: decimalFormatHint(locale) };
  };

  useEffect(() => {
    // Re-sync only when the value changed from outside (not while "0," is typed and still means 0).
    const current = parseDecimal(text, locale, options);
    const same = current.kind === 'valid' || current.kind === 'empty'
      ? Number(current.canonical || NaN) === Number(value || NaN) || current.canonical === value
      : false;
    if (same) return;
    // A half-typed text is left alone while the value is unchanged since it was last valid.
    if (current.kind === 'incomplete' || current.kind === 'invalid') return;
    setText(formatDecimalText(value, locale));
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [value, locale]);

  return (
    <LariFormInput
      {...props}
      inputMode="decimal"
      value={text}
      onChange={(event) => {
        const typed = event.target.value;
        if (!isDecimalTyping(typed, options)) return;
        setText(typed);
        const parsed = parseDecimal(typed, locale, options);
        if (parsed.kind === 'valid' || parsed.kind === 'empty') onValueChange(parsed.canonical);
        report.current?.(validityOf(typed, false));
      }}
      onBlur={(event) => {
        report.current?.(validityOf(text, true));
        onBlur?.(event);
      }}
    />
  );
}
