import { readFileSync } from 'node:fs';
import path from 'node:path';
import { describe, expect, test } from 'vitest';

const css = readFileSync(path.resolve(__dirname, '../../../../src/design-system/components/LariLoader.css'), 'utf8')
  .replace(/\/\*[\s\S]*?\*\//g, '');
const html = readFileSync(path.resolve(__dirname, '../../../../../../apps/oss-web/index.html'), 'utf8');

function rules(source: string): Array<{ selector: string; body: string }> {
  return [...source.matchAll(/([^{}@]+)\{([^{}]*)\}/g)].map((match) => ({ selector: match[1].trim(), body: match[2] }));
}

function bodyOf(selector: string): string {
  return rules(css)
    .filter((rule) => rule.selector.split(',').map((part) => part.trim()).includes(selector))
    .map((rule) => rule.body)
    .join(';');
}

/** Property names declared inside every `@keyframes` block of `source`. */
function keyframeProperties(source: string): Array<{ name: string; property: string }> {
  const found: Array<{ name: string; property: string }> = [];
  for (const match of source.matchAll(/@keyframes\s+([\w-]+)\s*\{/g)) {
    let depth = 1;
    let index = (match.index ?? 0) + match[0].length;
    const start = index;
    while (depth > 0 && index < source.length) {
      if (source[index] === '{') depth += 1;
      if (source[index] === '}') depth -= 1;
      index += 1;
    }
    const body = source.slice(start, index - 1);
    for (const declaration of body.matchAll(/([a-z-]+)\s*:\s*[^;{}]+;/g)) {
      found.push({ name: match[1], property: declaration[1] });
    }
  }
  return found;
}

describe('loader layout guards', () => {
  test('only the screen variant is out of flow, and it fills the viewport instead of hugging a corner', () => {
    const screenRule = bodyOf('.lari-loader--screen');
    expect(screenRule).toMatch(/position:\s*fixed/);
    expect(screenRule).toMatch(/inset:\s*0/);
    expect(screenRule).not.toMatch(/(^|;)\s*(top|left|right|bottom)\s*:/);
    const base = bodyOf('.lari-loader');
    expect(base).toMatch(/align-items:\s*center/);
    expect(base).toMatch(/justify-content:\s*center/);
    for (const selector of ['.lari-loader', '.lari-loader--page', '.lari-loader--inline', '.lari-loader__mark']) {
      expect(bodyOf(selector), selector).not.toMatch(/position:\s*(absolute|fixed)/);
    }
  });

  test('the page variant reserves height so the layout does not jump when it is replaced', () => {
    expect(bodyOf('.lari-loader--page')).toMatch(/min-height:\s*\d+px/);
    expect(bodyOf('.lari-loader--page')).toMatch(/width:\s*100%/);
  });

  test('the animations only touch transform, opacity and stroke-dashoffset', () => {
    const properties = keyframeProperties(css);
    expect(new Set(properties.map((entry) => entry.name)).size).toBeGreaterThanOrEqual(5);
    for (const { name, property } of properties) {
      expect(['transform', 'opacity', 'stroke-dashoffset'], `${name} animates ${property}`).toContain(property);
    }
  });

  test('reduced motion removes every moving part and keeps only an opacity breathe', () => {
    const block = css.slice(css.indexOf('@media (prefers-reduced-motion: reduce)'));
    expect(block).toMatch(/\.lari-mark__arc[\s\S]*display:\s*none/);
    expect(block).toMatch(/animation:\s*none/);
    expect(block).toMatch(/animation:\s*lari-mark-breathe/);
    // The shell-wide reduced-motion reset in App.css sets a 0.01 ms !important duration; the breathe must win over it.
    expect(block).toMatch(/animation-duration:\s*2\.4s\s*!important/);
    expect(html).toMatch(/lari-splash__mark \{[^}]*animation-duration: 2\.4s !important/);
    const breathe = keyframeProperties(css).filter((entry) => entry.name === 'lari-mark-breathe');
    expect(breathe.length).toBeGreaterThan(0);
    expect(breathe.every((entry) => entry.property === 'opacity')).toBe(true);
  });

  test('the colours come from the theme variables, so dark mode needs no extra rules', () => {
    expect(bodyOf('.lari-loader')).toContain('var(--ant-color-text-tertiary');
    expect(bodyOf('.lari-loader--screen')).toContain('var(--ant-color-bg-layout');
  });
});

describe('the pre-React splash markup', () => {
  test('is centred and fixed over the whole viewport', () => {
    const rule = html.match(/#lari-splash\s*\{([^}]*)\}/)?.[1] ?? '';
    expect(rule).toMatch(/position:\s*fixed/);
    expect(rule).toMatch(/inset:\s*0/);
    expect(rule).toMatch(/align-items:\s*center/);
    expect(rule).toMatch(/justify-content:\s*center/);
  });

  test('announces "Loading Lari.AI" as a polite status and needs no external resource', () => {
    expect(html).toMatch(/role="status"\s+aria-live="polite">Loading Lari\.AI</);
    const head = html.slice(0, html.indexOf('</head>'));
    expect(head).not.toMatch(/https?:\/\//);
    expect(html).not.toMatch(/<link[^>]+stylesheet/);
  });

  test('reads the same theme key the application writes', () => {
    const provider = readFileSync(path.resolve(__dirname, '../../../../src/design-system/theme/LariThemeProvider.tsx'), 'utf8');
    const key = provider.match(/STORAGE_KEY = '([^']+)'/)?.[1];
    expect(key).toBeTruthy();
    expect(html).toContain(`getItem('${key}')`);
  });

  test('honours prefers-reduced-motion and animates only cheap properties', () => {
    expect(html).toMatch(/@media \(prefers-reduced-motion: reduce\)/);
    const properties = keyframeProperties(html);
    expect(new Set(properties.map((entry) => entry.name)).size).toBeGreaterThanOrEqual(5);
    for (const { name, property } of properties) {
      expect(['transform', 'opacity', 'stroke-dashoffset'], `${name} animates ${property}`).toContain(property);
    }
  });
});
