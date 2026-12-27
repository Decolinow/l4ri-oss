export const phoneDigits = (value: string): string => value.replace(/\D/g, '');

/** Same rule as the server: at most the country and area codes and the last four digits. */
export function maskPhone(value: string): string {
  const digits = phoneDigits(value);
  const last = digits.slice(-4);
  return digits.length >= 12 && digits.startsWith('55') ? `+55 ${digits.slice(2, 4)} •••• ${last}` : `•••• ${last}`;
}

/** Brazilian mask while typing: `+55 (11) 98765-4321`. Another country code is left as `+digits`. */
export function formatPhoneInput(value: string): string {
  const digits = phoneDigits(value).slice(0, 15);
  if (!digits) return value.trim().startsWith('+') ? '+' : '';
  if (!digits.startsWith('55')) return `+${digits}`;
  const area = digits.slice(2, 4);
  const rest = digits.slice(4, 13);
  if (!area) return '+55';
  if (!rest) return `+55 (${area}`;
  const split = rest.length > 8 ? 5 : 4;
  return rest.length <= split ? `+55 (${area}) ${rest}` : `+55 (${area}) ${rest.slice(0, split)}-${rest.slice(split)}`;
}

/** A Brazilian number needs area code and 8 or 9 digits; others, E.164 length. */
export function isValidPhone(value: string): boolean {
  const digits = phoneDigits(value);
  if (digits.startsWith('55')) return digits.length === 12 || digits.length === 13;
  return digits.length >= 8 && digits.length <= 15;
}
