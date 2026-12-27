import { readFileSync } from 'node:fs';
import path from 'node:path';
import { describe, expect, test } from 'vitest';
import { readAppStyles } from '../../../appStyles.mjs';

const css = readAppStyles('src').replace(/\/\*[\s\S]*?\*\//g, '');
const px = (value: string | undefined) => Number.parseInt(value ?? '0', 10);

/** The body of the first rule for exactly this selector (a selector that follows a closing brace or starts the file). */
const rule = (selector: string): string => {
  const start = css.search(new RegExp(String.raw`(^|\})\s*` + selector.replace(/[.>()]/g, (c) => '\\' + c).replace(/ /g, String.raw`\s*`) + String.raw`\s*\{`));
  if (start < 0) return '';
  const open = css.indexOf('{', start);
  return css.slice(open + 1, css.indexOf('}', open));
};

/**
 * The approvals filters carry the placeholders "Start date", "End date" and "Any background status". On a 1440 px screen
 * they were squeezed on one non-wrapping row ("Star...", "Any backgroun..."): every control now has a width that fits its
 * placeholder and the row wraps instead of squeezing; on a phone each control takes the row.
 */
describe('approvals filter row', () => {
  const item = '.approvals-filters.ant-space > .ant-space-item';

  test('wraps at every width instead of squeezing the controls', () => {
    expect(rule('.approvals-filters.ant-space')).toContain('flex-wrap: wrap');
    expect(css).not.toMatch(/\.approvals-filters\.ant-space\s*\{[^}]*nowrap/);
  });

  test('every control is wide enough for its placeholder, the date range wider still', () => {
    expect(px(/min-width:\s*(\d+)px/.exec(rule(item))?.[1])).toBeGreaterThanOrEqual(190);
    expect(px(/min-width:\s*(\d+)px/.exec(rule(`${item}:has(.ant-picker-range)`))?.[1])).toBeGreaterThanOrEqual(280);
  });

  test('on a phone each control takes the whole row, without a minimum width that would overflow 390 px', () => {
    const tail = css.slice(css.indexOf('.approvals-filters.ant-space'));
    const phone = /@media \(max-width: 640px\)\s*\{([\s\S]*?\n\})/.exec(tail)?.[1] ?? '';
    expect(phone).toContain('flex: 1 1 100%');
    expect(phone).toContain('min-width: 0');
  });
});
