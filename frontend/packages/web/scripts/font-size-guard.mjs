/**
 * Minimum text size guard. Text is never smaller than 12px: every `font-size` declaration in
 * the package CSS and every numeric `fontSize` style in TSX must resolve to at least 12px.
 * Values that cannot be resolved statically (`var(...)`, `inherit`, `calc(...)`) are skipped;
 * `clamp(min, ...)` is judged by its minimum. `em` and `rem` are converted at 16px.
 */
export const MIN_FONT_SIZE_PX = 12;

/**
 * Documented exceptions for non-text uses (icon glyph sizing, numeric badges). Each entry is
 * `{ file, selector, reason }` where `selector` is the CSS rule's selector text. Keep it empty
 * unless a rule truly is not running text.
 */
export const FONT_SIZE_EXCEPTIONS = [];

const UNIT_PX = { px: 1, rem: 16, em: 16, pt: 96 / 72 };

export function toPx(value) {
  let text = value.trim().toLowerCase().replace(/\s*!important$/, '');
  const clamp = /^clamp\(\s*([^,]+),/.exec(text);
  if (clamp) text = clamp[1].trim();
  const match = /^(\d*\.?\d+)(px|rem|em|pt)?$/.exec(text);
  if (!match) return undefined;
  if (!match[2]) return Number(match[1]) === 0 ? 0 : undefined;
  return Number(match[1]) * UNIT_PX[match[2]];
}

function stripComments(css) {
  return css.replace(/\/\*[\s\S]*?\*\//g, (comment) => comment.replace(/[^\n]/g, ' '));
}

/** One entry per `font-size` declaration below the minimum: `{ line, selector, value, px }`. */
export function findSmallCssFontSizes(css, { file = '', exceptions = FONT_SIZE_EXCEPTIONS } = {}) {
  const text = stripComments(css);
  const offences = [];
  const selectorStack = [];
  let buffer = '';
  let line = 1;
  let bufferLine = 1;
  for (const char of text) {
    if (char === '\n') line += 1;
    if (char === '{') {
      selectorStack.push(buffer.trim().replace(/\s+/g, ' '));
      buffer = '';
      bufferLine = line;
    } else if (char === '}') {
      flush();
      selectorStack.pop();
      buffer = '';
    } else if (char === ';') {
      flush();
      buffer = '';
    } else {
      if (buffer.trim() === '' && /\S/.test(char)) bufferLine = line;
      buffer += char;
    }
  }
  flush();
  return offences;

  function flush() {
    const declaration = /^\s*font-size\s*:\s*([^;]+)$/i.exec(buffer);
    if (!declaration) return;
    const px = toPx(declaration[1]);
    if (px === undefined || px >= MIN_FONT_SIZE_PX) return;
    const selector = selectorStack[selectorStack.length - 1] ?? '';
    if (exceptions.some((entry) => entry.file === file && entry.selector === selector)) return;
    offences.push({ line: bufferLine, selector, value: declaration[1].trim(), px });
  }
}

/** One entry per numeric `fontSize` style value in TSX/TS source below the minimum. */
export function findSmallInlineFontSizes(source) {
  const offences = [];
  const pattern = /\bfontSize\s*:\s*(?:(\d*\.?\d+)|(['"`])(\d*\.?\d+)(px|rem|em)?\2)/g;
  let match;
  while ((match = pattern.exec(source)) !== null) {
    const unit = match[4] ?? 'px';
    const raw = match[1] ?? match[3];
    const px = Number(raw) * UNIT_PX[unit];
    if (px < MIN_FONT_SIZE_PX) {
      offences.push({ line: source.slice(0, match.index).split('\n').length, value: match[0], px });
    }
  }
  return offences;
}
