import { t } from '../i18n';
/** The decimal separator the locale writes ("." for en-US, "," for pt-BR). */
export function decimalSeparatorFor(locale: string): string {
  try {
    return new Intl.NumberFormat(locale).formatToParts(1.5).find((part) => part.type === 'decimal')?.value ?? '.';
  } catch {
    return '.';
  }
}

export interface DecimalParseOptions {
  /** A leading minus sign is accepted (default false: amounts and prices are not negative). */
  allowNegative?: boolean;
}

/** `valid`: a number (`canonical` holds it); `empty`: nothing typed; `incomplete`: a number in progress ("5,", "-"); `invalid`: not a number. */
export type DecimalParse =
  | { kind: 'valid'; canonical: string }
  | { kind: 'empty'; canonical: '' }
  | { kind: 'incomplete'; canonical: null }
  | { kind: 'invalid'; canonical: null };

const asPattern = (character: string) => (character === '.' ? String.raw`\.` : character);

/**
 * Reads what a person typed. The locale decides the separators: the decimal separator is "." in en-US and "," in pt-BR, and
 * the other character groups thousands ("1,500" is 1500 in en-US, "1.500" is 1500 in pt-BR, "1.500,25" is 1500.25 in pt-BR). A
 * group must have exactly three digits, so "1,5" in en-US and "1.5" in pt-BR are rejected as ambiguous instead of guessed, and
 * so is anything with two decimal separators ("1.2.3"). A trailing separator ("5.") is a number in progress, not a value.
 */
export function parseDecimal(text: string, locale: string, options: DecimalParseOptions = {}): DecimalParse {
  const decimal = decimalSeparatorFor(locale);
  const group = decimal === '.' ? ',' : '.';
  const trimmed = text.trim();
  if (trimmed === '') return { kind: 'empty', canonical: '' };
  const negative = trimmed.startsWith('-');
  if (negative && !options.allowNegative) return { kind: 'invalid', canonical: null };
  const body = negative ? trimmed.slice(1) : trimmed;
  if (body === '') return { kind: 'incomplete', canonical: null };

  const d = asPattern(decimal);
  const g = asPattern(group);
  const grouped = String.raw`(?:\d+|\d{1,3}(?:${g}\d{3})+)`;
  const pattern = new RegExp(String.raw`^(${grouped})?(?:${d}(\d+))?$`);
  const incompleteMatch = body.endsWith(decimal) ? body.slice(0, -1) : null;
  if (incompleteMatch !== null && (incompleteMatch === '' || new RegExp(`^${grouped}$`).test(incompleteMatch))) {
    return { kind: 'incomplete', canonical: null };
  }
  const match = pattern.exec(body);
  if (!match || (match[1] === undefined && match[2] === undefined)) return { kind: 'invalid', canonical: null };
  const whole = match[1] ?? '0';
  // A grouped number never starts with a zero ("0,500" is a typo, not 500).
  if (whole.includes(group) && whole.startsWith('0')) return { kind: 'invalid', canonical: null };
  const digits = whole.split(group).join('');
  const canonical = `${negative ? '-' : ''}${digits}${match[2] !== undefined ? `.${match[2]}` : ''}`;
  return { kind: 'valid', canonical };
}

/**
 * The canonical decimal string ("0.5") of a number the person typed, `''` for nothing typed, or `null` when it is not
 * a complete number (see `parseDecimal`).
 */
export function parseDecimalText(text: string, locale: string, options: DecimalParseOptions = {}): string | null {
  return parseDecimal(text, locale, options).canonical;
}

/** True while the text can still become a number: digits, the two separators and, when allowed, a leading minus. */
export function isDecimalTyping(text: string, options: DecimalParseOptions = {}): boolean {
  return (options.allowNegative ? /^-?[\d.,]*$/ : /^[\d.,]*$/).test(text.trim());
}

/** The message that names the way to write a number in this locale. */
export function decimalFormatHint(locale: string): string {
  const decimal = decimalSeparatorFor(locale);
  return t('Enter a number such as 1500 or 1500{decimal}25, with or without a thousands separator.', { decimal });
}

/** Shows a canonical decimal string ("0.5") with the locale separator ("0,5"). */
export function formatDecimalText(canonical: string, locale: string): string {
  const separator = decimalSeparatorFor(locale);
  return separator === '.' ? canonical : canonical.replace('.', separator);
}

/**
 * What a stepped number field reads from its text, as a canonical string: `''` for nothing and `'NaN'` for what is not a number.
 * The locale decides the separators as in `parseDecimal`. A single other separator that cannot group thousands ("0.50" in pt-BR,
 * "0,5" in en-US) is read as the decimal one: such a field has no place for an error, and dropping the separator would multiply
 * the amount.
 */
export function parseNumberText(text: string, locale: string): string {
  const cleaned = text.replace(/R\$|US\$|[$\s]/g, '');
  const parsed = parseDecimal(cleaned, locale, { allowNegative: true });
  if (parsed.kind === 'valid' || parsed.kind === 'empty') return parsed.canonical;
  if (cleaned === '-') return cleaned;
  return /^-?(\d+[.,]\d*|[.,]\d+)$/.test(cleaned) ? cleaned.replace(',', '.').replace(/\.$/, '') : 'NaN';
}
