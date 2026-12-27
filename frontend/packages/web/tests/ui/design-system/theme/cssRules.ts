import { readFileSync } from 'node:fs';
import path from 'node:path';
import { readAppStyles } from '../../../appStyles.mjs';

/** Minimal reader for the flat rules of the shared stylesheet, for CSS guard tests. */
const css = readAppStyles('src')
  .replace(/\/\*[\s\S]*?\*\//g, '');

/**
 * Declarations of every top-level rule whose selector list contains `selector` exactly,
 * merged in source order. Rules inside @media blocks are matched by their own selector too;
 * pass `media` to read only the rules inside a given at-rule such as `(max-width: 700px)`.
 */
export function declarations(selector: string, media?: string): Record<string, string> {
  const source = media ? mediaBody(media) : css;
  const found: Record<string, string> = {};
  for (const match of source.matchAll(/([^{}]+)\{([^{}]*)\}/g)) {
    const selectors = match[1].split(',').map((entry) => entry.trim());
    if (!selectors.includes(selector)) continue;
    for (const declaration of match[2].split(';')) {
      const separator = declaration.indexOf(':');
      if (separator > 0) found[declaration.slice(0, separator).trim()] = declaration.slice(separator + 1).trim();
    }
  }
  return found;
}

function mediaBody(query: string): string {
  // Every block of that at-rule counts: a stylesheet repeats the same breakpoint in several places.
  const bodies: string[] = [];
  let from = 0;
  for (let start = css.indexOf(`@media ${query}`, from); start >= 0; start = css.indexOf(`@media ${query}`, from)) {
    const open = css.indexOf('{', start);
    let depth = 0;
    let index = open;
    for (; index < css.length; index += 1) {
      if (css[index] === '{') depth += 1;
      if (css[index] === '}') {
        depth -= 1;
        if (depth === 0) break;
      }
    }
    bodies.push(css.slice(open + 1, index));
    from = index + 1;
  }
  return bodies.join(' ');
}
