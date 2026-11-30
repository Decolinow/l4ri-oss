// Small helpers shared by the harness: timing, redaction, vector maths, text matching.

export const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms));

/** A redactor seeded with values that must never reach the console or a report. */
export class Redactor {
  #secrets = new Set();

  add(value) {
    if (typeof value === 'string' && value.length >= 6) this.#secrets.add(value);
  }

  redact(text) {
    let out = typeof text === 'string' ? text : String(text);
    for (const secret of this.#secrets) out = out.split(secret).join('***');
    out = out.replace(/Bearer\s+[A-Za-z0-9._~+/=-]{12,}/g, 'Bearer ***');
    out = out.replace(/\bsk-[A-Za-z0-9_-]{16,}/g, '***');
    out = out.replace(/("(?:accessToken|password|apiKey|token|secret)"\s*:\s*")[^"]*"/gi, '$1***"');
    return out;
  }
}

export const redactor = new Redactor();

export function cosine(a, b) {
  let dot = 0;
  let na = 0;
  let nb = 0;
  for (let i = 0; i < a.length; i++) {
    dot += a[i] * b[i];
    na += a[i] * a[i];
    nb += b[i] * b[i];
  }
  return dot / (Math.sqrt(na) * Math.sqrt(nb) || 1);
}

export const norm = (text) => String(text ?? '').toLowerCase().replace(/\s+/g, ' ');

/** True when the text contains the fact; a fact can be a string, or an array of alternatives of which one must match. */
export function hasFact(text, fact) {
  const haystack = norm(text);
  const alternatives = Array.isArray(fact) ? fact : [fact];
  return alternatives.some((alternative) => {
    const needle = norm(alternative);
    // A bare number must match as a whole number (15 is not 1536).
    if (/^[\d.,]+$/.test(needle)) return new RegExp(`(?<![\\d.,])${needle.replace(/[.,]/g, '[.,]?')}(?![\\d])`).test(haystack);
    return haystack.includes(needle);
  });
}

export function stamp(date = new Date()) {
  const p = (n, w = 2) => String(n).padStart(w, '0');
  return `${date.getUTCFullYear()}${p(date.getUTCMonth() + 1)}${p(date.getUTCDate())}t${p(date.getUTCHours())}${p(date.getUTCMinutes())}${p(date.getUTCSeconds())}`;
}

export function ms(value) {
  return value < 1000 ? `${Math.round(value)} ms` : `${(value / 1000).toFixed(1)} s`;
}

export function errorMessage(error) {
  return error instanceof Error ? error.message : String(error);
}

/** Truncates text for a report without cutting a line of evidence to nothing. */
export function clip(text, max = 400) {
  const value = typeof text === 'string' ? text : JSON.stringify(text);
  if (value === undefined) return '';
  return value.length > max ? `${value.slice(0, max)}... (${value.length} characters)` : value;
}
