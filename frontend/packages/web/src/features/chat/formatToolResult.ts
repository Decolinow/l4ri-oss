function tryParse(text: string): unknown {
  try {
    return JSON.parse(text);
  } catch {
    return undefined;
  }
}

function decodeUnicodeEscapes(text: string): string {
  return text.replace(/\\u([0-9a-fA-F]{4})/g, (_match, hex: string) => String.fromCharCode(parseInt(hex, 16)));
}

const isContainer = (value: unknown): value is object => typeof value === 'object' && value !== null;

/**
 * Display form of a tool result. A JSON object or array is pretty-printed; a JSON string (a result that was
 * serialised twice) is unwrapped first; literal `\uXXXX` escapes (for example `"` for a quote, as .NET writes
 * them) are decoded. Anything else is shown as it is. Display only: callers keep the exact string for stored data.
 */
export function formatToolResultForDisplay(result: string): string {
  const trimmed = result.trim();
  if (!trimmed) return result;

  let value = tryParse(trimmed);
  if (typeof value === 'string') {
    const inner = tryParse(value.trim());
    if (isContainer(inner)) value = inner;
  }
  if (isContainer(value)) return JSON.stringify(value, null, 2);

  const decoded = decodeUnicodeEscapes(result);
  if (decoded !== result) {
    const reparsed = tryParse(decoded.trim());
    if (isContainer(reparsed)) return JSON.stringify(reparsed, null, 2);
  }
  return typeof value === 'string' ? value : decoded;
}
