import type { Locale } from 'antd/es/locale';
import enUSModule from 'antd/locale/en_US.js';
import ptBRModule from 'antd/locale/pt_BR.js';
import dayjs from 'dayjs';
import 'dayjs/locale/pt-br.js';
import type { LariLanguage } from '../../app/preferences/userPreferences';

// The locale packs are CommonJS: a bundler hands over the locale itself, Node's ESM loader the module object around it.
const unwrap = (pack: Locale): Locale => (pack as Locale & { default?: Locale }).default ?? pack;
const enUS = unwrap(enUSModule);
const ptBR = unwrap(ptBRModule);

// The pack writes typed dates as 2026-12-23; a Brazilian reader expects 23/12/2026.
// The pack has no word for the clear button of inputs and selects, which then reads "Clear".
const PT_BR: Locale = { ...ptBR, global: { ...ptBR.global!, clear: 'Limpar' }, DatePicker: { ...ptBR.DatePicker!, lang: { ...ptBR.DatePicker!.lang, fieldDateFormat: 'DD/MM/YYYY' } } };

/**
 * The antd locale pack follows the interface language of the user, never the tenant locale, so built-in texts (date picker,
 * empty, pagination) match the product's own texts. The dayjs locale (month and day names of the pickers) follows it too.
 */
export function antdLocaleFor(language: LariLanguage): Locale {
  dayjs.locale(language === 'pt-BR' ? 'pt-br' : 'en');
  return language === 'pt-BR' ? PT_BR : enUS;
}
