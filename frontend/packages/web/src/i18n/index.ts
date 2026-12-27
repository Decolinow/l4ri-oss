/**
 * Interface translation. The English text is the key: `t('Save name')` shows the text itself in English and looks it up in the
 * catalog of the user's language otherwise, so a text without a translation still reads correctly. The package ships its own
 * Portuguese catalog; a product module adds its texts with {@link registerMessages}.
 *
 * `t` reads the current language when it is called: call it while rendering (or in an event handler), never in a module-level
 * constant. A constant keeps the English text, marked with {@link msg}, and the screen calls `t` on it.
 */
import { getLanguage, type LariLanguage } from '../app/preferences/userPreferences';

export { getLanguage, setDefaultLanguage, LANGUAGES, type LariLanguage } from '../app/preferences/userPreferences';

/** A translated text, or its singular and plural forms. */
export type LariMessage = string | { one: string; other: string };
export type LariMessages = Record<string, LariMessage>;
export type LariMessageValues = Record<string, string | number>;

/** Downloads the translations of one language; several catalogs may be returned, the later ones winning. */
export type LariLanguageLoader = () => Promise<LariMessages | readonly LariMessages[]>;

interface LanguageState {
  /** Texts given with {@link registerMessages}; they win over downloaded ones. */
  registered: LariMessages;
  downloaded: LariMessages;
  loaders: LariLanguageLoader[];
  /** How many of the loaders are already in `downloaded`. */
  applied: number;
  pending?: Promise<void>;
}

const languages: Partial<Record<LariLanguage, LanguageState>> = {};
// A declaration, not a constant: the loader below is registered while this module is still being read.
function stateOf(language: LariLanguage): LanguageState {
  return (languages[language] ??= { registered: {}, downloaded: {}, loaders: [], applied: 0 });
}
const lookup = (language: LariLanguage, text: string): LariMessage | undefined => {
  const state = languages[language];
  return state?.registered[text] ?? state?.downloaded[text];
};

/** Adds (or replaces) the translations of a language. A module calls it once, before the application renders. */
export function registerMessages(language: LariLanguage, messages: LariMessages): void {
  const state = stateOf(language);
  state.registered = { ...state.registered, ...messages };
}

/**
 * Adds translations that are downloaded only when the language is used. A module calls it once, before the application
 * renders; the application waits for {@link ensureLanguage} before it draws a screen in that language.
 */
export function registerLanguageLoader(language: LariLanguage, loader: LariLanguageLoader): void {
  stateOf(language).loaders.push(loader);
}

/** True when everything registered for the language has been downloaded. */
export function isLanguageReady(language: LariLanguage): boolean {
  const state = languages[language];
  return !state || state.applied === state.loaders.length;
}

/**
 * Downloads what is still missing of a language. A download that fails does not reject: the texts stay in English and the
 * next call tries again.
 */
export function ensureLanguage(language: LariLanguage): Promise<void> {
  if (isLanguageReady(language)) return Promise.resolve();
  const state = stateOf(language);
  state.pending ??= (async () => {
    try {
      while (state.applied < state.loaders.length) {
        const batch = state.loaders.slice(state.applied);
        const catalogs = (await Promise.all(batch.map((loader) => loader()))).flat();
        state.downloaded = Object.assign({}, state.downloaded, ...catalogs);
        state.applied += batch.length;
      }
    } catch (error) {
      console.error(`Could not download the ${language} texts`, error);
    } finally {
      state.pending = undefined;
    }
  })();
  return state.pending;
}

registerLanguageLoader('pt-BR', () => import('./pt-BR').then((module) => module.PT_BR));

/** Marks a text kept in a constant for translation; returns it unchanged. */
export const msg = <T extends string>(text: T): T => text;

const fill = (text: string, values?: LariMessageValues): string =>
  values ? text.replace(/\{(\w+)\}/g, (match, name: string) => (name in values ? String(values[name]) : match)) : text;

/** The text in the user's language, with `{name}` placeholders replaced by `values`. */
export function t(text: string, values?: LariMessageValues): string {
  const message = lookup(getLanguage(), text);
  return fill(typeof message === 'string' ? message : message?.other ?? text, values);
}

/**
 * The singular or plural text for `count`, by the plural rules of the language. The catalog key is the English plural text.
 * `{count}` is replaced by the number written in the user's language unless `values` gives another one.
 */
export function tn(count: number, one: string, other: string, values?: LariMessageValues): string {
  const language = getLanguage();
  const message = lookup(language, other);
  const forms = typeof message === 'object' ? message : undefined;
  // The CLDR rules call 0 singular in Portuguese ("0 vídeo"); in Brazil people write "0 vídeos".
  const category = count !== 0 && new Intl.PluralRules(forms ? language : 'en-US').select(count) === 'one' ? 'one' : 'other';
  const text = forms ? forms[category] : category === 'one' ? one : other;
  return fill(text, { count: new Intl.NumberFormat(language).format(count), ...values });
}
