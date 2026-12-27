import { getLanguage } from '../../i18n';

/** A time zone by the name people use ("horário de Brasília"); the identifier where the browser has none. */
export function zoneName(zone: string): string {
  try {
    const parts = new Intl.DateTimeFormat(getLanguage(), { timeZone: zone, timeZoneName: 'longGeneric' }).formatToParts(new Date());
    const name = parts.find((part) => part.type === 'timeZoneName')?.value;
    // Some browsers say "standard time" for a zone that has no other: the plain name is what people use.
    return name?.replace('Horário Padrão ', 'Horário ') ?? zone;
  } catch {
    return zone;
  }
}

/** The same name inside a sentence: Portuguese does not capitalize it there. */
export function zoneNameInSentence(zone: string): string {
  const name = zoneName(zone);
  return getLanguage().startsWith('pt') && name !== zone ? name.charAt(0).toLocaleLowerCase() + name.slice(1) : name;
}
