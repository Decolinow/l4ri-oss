/**
 * Link hygiene for URLs that come from imports, web search and other people's data. A value is linkable only when it parses as an
 * absolute URL with one of the schemes below; anything else (javascript:, data:, vbscript:, file:, a relative path, an empty value)
 * is not. React 19 already blocks javascript: URLs, so this is defence in depth that also keeps data: and file: out.
 */
const LINK_PROTOCOLS = new Set(['http:', 'https:', 'mailto:', 'tel:']);

/** The normalised href for an http, https, mailto or tel URL, or null. */
export function safeLinkHref(value: string | null | undefined): string | null {
  if (!value) return null;
  const text = value.trim();
  // A control character or a space inside the value is how a scheme is hidden from a naive check ("java\tscript:").
  if (!text || /[\u0000-\u001f\u007f\s]/.test(text)) return null;
  try {
    const url = new URL(text);
    return LINK_PROTOCOLS.has(url.protocol) ? url.href : null;
  } catch {
    return null;
  }
}
