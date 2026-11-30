// Names of the objects the UI tests create. Stable (no timestamp, no random part) so that the lists of the console look the same after every
// run and a stopped run is swept at the start of the next one. Everything a UI test creates carries the prefix `lari-ui-tmp-`; the API harness
// uses `lari-demo-tmp-` and the two sweeps never touch each other's objects.
export const UI_TMP_PREFIX = 'lari-ui-tmp-';
/** Identifier style (tools, placeholders): letters, digits and underscores only. */
export const UI_TMP_IDENT_PREFIX = 'lari_ui_tmp_';

/** True for a name made by the UI tests (either style). */
export const isUiTmpName = (name) => {
  const value = String(name ?? '');
  return value.startsWith(UI_TMP_PREFIX) || value.startsWith(UI_TMP_IDENT_PREFIX);
};

const SLUG = /^[a-z0-9]+(?:-[a-z0-9]+)*$/;

/** `lari-ui-tmp-<slug>`; the slug is lowercase words joined by hyphens. */
export function uiTmpName(slug) {
  if (!SLUG.test(String(slug))) throw new Error(`'${slug}' is not a valid name part: use lowercase words joined by hyphens`);
  return `${UI_TMP_PREFIX}${slug}`;
}

/** `lari_ui_tmp_<slug>` with underscores, for the objects whose name must be an identifier. */
export function uiTmpIdent(slug) {
  return `${UI_TMP_IDENT_PREFIX}${uiTmpName(slug).slice(UI_TMP_PREFIX.length).replace(/-/g, '_')}`;
}

/** The first message of a chat test starts with the prefix, so the session list shows (and the sweep finds) its title. */
export const chatPrompt = (slug, text) => `${uiTmpName(slug)}: ${text}`;
