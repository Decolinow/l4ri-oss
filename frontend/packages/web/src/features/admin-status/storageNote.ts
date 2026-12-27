import { msg, t } from '../../i18n';

/** The sentences the server joins into the note of a storage card; anything else is shown as written. */
const SENTENCES: string[] = [
  msg('A provider that cannot list sizes is shown as not supported.'),
  msg('Objects are reported per provider, not per usage.'),
];

export function storageNoteText(note: string): string {
  return note.split(/(?<=\.)\s+/).map((sentence) => {
    const limit = /^A listing stops after ([\d.,]+) objects; the figures of a truncated provider are lower bounds\.$/.exec(sentence)?.[1];
    if (limit) return t('A listing stops after {count} objects; the figures of a truncated provider are lower bounds.', { count: limit });
    return SENTENCES.includes(sentence) ? t(sentence) : sentence;
  }).join(' ');
}
