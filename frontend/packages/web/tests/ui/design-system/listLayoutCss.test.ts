import fs from 'node:fs';
import path from 'node:path';
import { describe, expect, it } from 'vitest';
import { readAppStyles } from '../../appStyles.mjs';

const css = readAppStyles('src').replace(/\r\n/g, '\n');
const headerCss = fs.readFileSync(path.resolve(__dirname, '../../../src/design-system/layouts/LariPageHeader.css'), 'utf8').replace(/\r\n/g, '\n');
const tabsCss = fs.readFileSync(path.resolve(__dirname, '../../../src/design-system/components/LariTabs.css'), 'utf8').replace(/\r\n/g, '\n');

function block(source: string, selector: string): string {
  const start = source.indexOf(`${selector} {`);
  if (start < 0) return '';
  return source.slice(start, source.indexOf('}', start) + 1);
}

describe('list and filter layout stylesheet', () => {
  it('lays the run filters out by the width of their own container and never collapses a select into a sliver', () => {
    expect(block(css, '.run-history-filters')).toContain('container-type: inline-size');
    expect(block(css, '.run-history-filter-row')).toMatch(/minmax\(9\.5rem, 1fr\)/);
    expect(css).toMatch(/@container \(max-width: 879px\) \{\s*\.run-history-filter-row \{\s*grid-template-columns: repeat\(auto-fill, minmax\(min\(10rem, 100%\), 1fr\)\)/);
    expect(css).toMatch(/@container \(max-width: 479px\) \{\s*\.run-history-filter-row \{\s*grid-template-columns: minmax\(0, 1fr\)/);
  });

  it('keeps a tag of a chip list inside its cell so it never runs under the row actions', () => {
    expect(block(css, '.catalog-chips')).toMatch(/min-width: 0/);
    expect(block(css, '.catalog-chips')).toMatch(/max-width: 100%/);
    const tag = block(css, '.catalog-chips .ant-tag');
    expect(tag).toMatch(/max-width: 100%/);
    expect(tag).toMatch(/overflow: hidden/);
    expect(tag).toMatch(/text-overflow: ellipsis/);
    // The value box of a record-row field is a flex item whose width is its content: it must be capped at the field, or the chips never see a narrower box.
    expect(block(css, '.lari-dt-row__pair dd,\n.lari-dt-fields__pair dd')).toContain('max-width: 100%');
  });

  it('breaks a long audit detail value at word boundaries, not inside a word', () => {
    const value = block(css, '.audit-detail__row > :last-child');
    expect(value).toContain('overflow-wrap: break-word');
    expect(value).not.toContain('anywhere');
  });

  // jsdom lays nothing out, so the guard is on the rules that stop a badge from taking a second line.
  it('never lets a badge of a record row take a second line', () => {
    const rule = block(css, '.lari-dt-row__status .ant-tag,\n.lari-dt-row .lari-status-tag.ant-tag,\n.lari-dt-row .lari-dt-chip-label');
    expect(rule).toContain('white-space: nowrap');
    expect(rule).toContain('overflow-wrap: normal');
  });

  it('gives every field column of a one-line row a minimum width', () => {
    expect(css).toContain('repeat(var(--dt-meta-count, 1), minmax(104px, 1fr))');
  });

  it('keeps money and number values on one line', () => {
    expect(block(css, '.lari-dt-row__pair--money dd')).toContain('white-space: nowrap');
  });

  it('turns a short toolbar into two lines with the actions beside the search, not alone', () => {
    expect(block(css, '.lari-dt-toolbar')).toContain('container: lari-dt-toolbar / inline-size');
    expect(css).toMatch(/@container lari-dt-toolbar \(max-width: 1099px\) \{\s*\.lari-dt-search ~ \.lari-dt-toolbar__actions:not\(\.lari-dt-toolbar__actions--last\) \{\s*order: 2;/);
  });

  it('does not push a lone sort control to a second line', () => {
    expect(css).toContain('.lari-dt-search ~ .lari-dt-toolbar__actions:not(.lari-dt-toolbar__actions--last)');
    expect(css).toContain('.lari-dt-toolbar__filters:not(.lari-dt-toolbar__filters--sort-only)');
  });

  it('keeps the colon of a description label against the label', () => {
    expect(block(css, '.ant-descriptions-item-label::after')).toContain('margin-inline: 0 var(--lari-space-2)');
  });

  it('balances the fields of the two-line row so a single field is not left alone', () => {
    expect(block(css, ".lari-dt[data-list-tier='sm'] .lari-dt-row__meta")).toContain('repeat(auto-fit, minmax(160px, 1fr))');
  });

  it('lets one or two long fields of the two-line row use the whole line instead of a narrow column', () => {
    expect(block(css, ".lari-dt[data-list-tier='sm'] .lari-dt-row__meta")).not.toContain('auto-fill');
  });

  it('wraps a long agent model instead of cutting it and shows the hierarchy as a column', () => {
    expect(block(css, '.agent-list__model-line')).toContain('overflow-wrap: anywhere');
    expect(block(css, '.agent-list__hierarchy')).toContain('flex-direction: column');
  });

  it('lets the title of a phone row keep a minimum width and sends wide actions under it', () => {
    expect(block(css, ".lari-dt[data-list-tier='xs'] .lari-dt-row")).toMatch(/display: flex;[\s\S]*flex-wrap: wrap/);
    expect(block(css, ".lari-dt[data-list-tier='xs'] .lari-dt-row__title")).toMatch(/flex: 1 1 11rem/);
    expect(block(css, ".lari-dt[data-list-tier='xs'] .lari-dt-row__title")).toMatch(/min-width: min\(11rem, 100%\)/);
    expect(block(css, ".lari-dt[data-list-tier='xs'] .lari-dt-row__actions")).toMatch(/margin-inline-start: auto/);
    expect(block(css, ".lari-dt[data-list-tier='xs'] .lari-dt-row__meta")).toMatch(/flex: 1 0 100%/);
  });

  it('shortens the rows of density="compact" on phones only and keeps the wide layouts as they are', () => {
    expect(block(css, ".lari-dt--compact[data-list-tier='xs'] .lari-dt-row")).toMatch(/padding-block: var\(--lari-space-2\)/);
    expect(block(css, ".lari-dt--compact[data-list-tier='xs'] .lari-dt-row__pair")).toMatch(/flex-direction: row/);
    expect(css.match(/\.lari-dt--compact/g)?.length).toBe(3);
    expect(css.match(/\.lari-dt--compact(?!\[data-list-tier='xs'\])/g)).toBeNull();
  });

  it('keeps the main action beside the title below 576 px and the secondary actions on the row under it', () => {
    const phoneStart = headerCss.indexOf('@media (max-width: 575px) {');
    const phone = headerCss.slice(phoneStart);
    const row = '.lari-page-header .lari-page-header__row > .lari-page-header__actions';
    expect(block(phone, row)).toContain('display: contents');
    const beside = block(phone, `${row} > .lari-page-header__primary,\n  ${row} > .ant-btn-icon-only,\n  ${row} > .ant-tag`);
    expect(beside).toContain('order: 1');
    expect(beside).toContain('flex: 0 0 auto');
    expect(block(phone, `${row} > *`)).toContain('order: 3');
    expect(block(phone, `${row} > .lari-page-header__primary > .ant-btn`)).toContain('width: auto');
    // The description waits behind the information icon; wide screens keep it and hide the icon.
    expect(block(phone, '.lari-page-header .lari-page-header__heading .lari-page-header__subtitle:not(.lari-page-header__subtitle--open)')).toContain('display: none');
    expect(block(headerCss.slice(0, phoneStart), '.lari-page-header__more.ant-btn')).toContain('display: none');
    // Outside the phone query the wrapper of the primary action does not change the layout, and the old grid is gone.
    expect(block(css, '.lari-page-header__primary')).toContain('display: contents');
    expect(css).not.toContain('.lari-page-header__actions:has(> :nth-child(2))');
  });

  it('lets no tab bar scroll on its own', () => {
    expect(block(tabsCss, '.lari-tabs-root > .ant-tabs')).toContain('overflow: visible');
  });
});

describe('tab bar overflow edge', () => {
  it('fades the edge of an overflowing tab bar instead of cutting a label in half', () => {
    const rule = block(tabsCss, '.lari-tabs-root > .ant-tabs-top > .ant-tabs-nav .ant-tabs-nav-wrap-ping-right');
    expect(rule).toContain('mask-image: linear-gradient(to right');
  });
});
