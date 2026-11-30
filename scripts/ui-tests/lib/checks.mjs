// Pure helpers of the UI tests (no browser): viewports, the rules that turn collected browser noise into failures, geometry verdicts and
// locale number handling. Unit tests: scripts/tests/ui-tests-helpers.test.mjs.

/** The three layouts every route is rendered in. */
export const VIEWPORTS = {
  desktop: { width: 1440, height: 900 },
  mobile: { width: 390, height: 844 }
};
export const THEMES = ['light', 'dark'];

/** The smallest tap target of a primary action on a phone, in CSS pixels. */
export const MIN_TAP_TARGET = 44;

/** A rule is a RegExp or { text?: RegExp, url?: RegExp, status?: number }; an entry is allowed when every given part matches. */
export function isAllowed(entry, rules = []) {
  return rules.some((rule) => {
    if (rule instanceof RegExp) return rule.test(entry.text ?? '');
    return (!rule.text || rule.text.test(entry.text ?? '')) && (!rule.url || rule.url.test(entry.url ?? '')) && (rule.status === undefined || rule.status === entry.status);
  });
}

/** Splits collected entries into the ones that fail the scenario and the ones a scenario declared as expected (kept for the report). */
export function partitionEntries(entries, rules = []) {
  const failures = [];
  const expected = [];
  for (const entry of entries) (isAllowed(entry, rules) ? expected : failures).push(entry);
  return { failures, expected };
}

/** Browser messages that are noise of the test run itself and never a product problem (the page is being closed or navigated away). */
const NOISE = [/net::ERR_ABORTED/i, /Target page, context or browser has been closed/i];
export const isNoise = (text) => NOISE.some((pattern) => pattern.test(String(text ?? '')));

/** A page is wider than its window when the document scrolls horizontally (a tolerance of 1 px absorbs rounding). */
export function overflowsHorizontally({ scrollWidth, clientWidth }, tolerance = 1) {
  return scrollWidth - clientWidth > tolerance;
}

/** targets: [{ name, width, height }] of the primary actions; returns the ones smaller than `min` in either direction. */
export function smallTargets(targets, min = MIN_TAP_TARGET) {
  return targets.filter((target) => Math.round(target.width) < min || Math.round(target.height) < min);
}

/** controls: [{ tag, name, hidden? }]; returns the ones with no accessible name (an icon button must have one). */
export function unnamedControls(controls) {
  return controls.filter((control) => !control.hidden && !String(control.name ?? '').trim());
}

// ---- numbers in the locale of the tenant ----------------------------------------------------------------------------------

export function decimalSeparator(locale) {
  return new Intl.NumberFormat(locale).formatToParts(1.1).find((part) => part.type === 'decimal')?.value ?? '.';
}

export function groupSeparator(locale) {
  return new Intl.NumberFormat(locale, { useGrouping: true }).formatToParts(11111).find((part) => part.type === 'group')?.value ?? ',';
}

/** What a person types in a number field of that locale (no grouping), for example 12,5 in pt-BR. */
export function typedNumber(value, locale, { fraction = 2 } = {}) {
  return new Intl.NumberFormat(locale, { useGrouping: false, minimumFractionDigits: fraction, maximumFractionDigits: fraction }).format(value);
}

/** Reads a number the console showed (with the grouping and decimal separators of the locale, a currency symbol or a percent sign around it). */
export function parseLocaleNumber(text, locale) {
  const decimal = decimalSeparator(locale);
  const group = groupSeparator(locale);
  let body = String(text).replace(/[^\d.,\s  '-]/g, '').trim();
  if (!body) return Number.NaN;
  body = body.split(group).join('').replace(/[\s  ']/g, '');
  if (decimal !== '.') body = body.replace(decimal, '.');
  return Number(body);
}

// ---- keyboard ------------------------------------------------------------------------------------------------------------

/** A focus order is acceptable when the first element of the dialog is reached before anything outside it (focus is trapped) and every step stayed inside. */
export function focusStayedInside(steps) {
  return steps.length > 0 && steps.every((step) => step.insideDialog);
}
