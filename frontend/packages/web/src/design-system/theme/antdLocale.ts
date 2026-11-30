import type { Locale } from 'antd/es/locale';
import enUS from 'antd/locale/en_US.js';

/**
 * The antd locale pack is always English: the product's own texts are English, so antd's built-in
 * texts (date picker, empty, pagination) must not switch language with the tenant locale. Dates,
 * numbers and money still follow the tenant locale through `useFormatters`.
 */
export const LARI_ANTD_LOCALE: Locale = enUS;
