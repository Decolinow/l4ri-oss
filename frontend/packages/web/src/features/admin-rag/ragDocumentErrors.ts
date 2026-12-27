import { msg } from '../../i18n';

/** What went wrong with a document, in words. The server's own text stays under the technical details. */
const KNOWN_ERRORS: ReadonlyArray<[RegExp, string]> = [
  [/empty|no (readable |extractable )?(text|content)/i, msg('No text could be read from the file.')],
  [/unsupported|not supported|no (reader|extractor)/i, msg('This type of file cannot be read.')],
  [/too large|too many|exceeds|size limit/i, msg('The document is larger than the limit. Split it into smaller files.')],
  [/time(d)?[ -]?out|deadline|took too long/i, msg('Indexing took too long. Try again.')],
  [/embedding|dimension/i, msg('The embedding model refused the content. Check the model of the collection and try again.')],
];

export function documentErrorText(error: string | null | undefined): string {
  return KNOWN_ERRORS.find(([pattern]) => pattern.test(error ?? ''))?.[1] ?? msg('The document could not be indexed.');
}
