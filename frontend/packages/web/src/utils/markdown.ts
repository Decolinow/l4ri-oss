import { marked } from 'marked';
import DOMPurify from 'dompurify';

/**
 * Markdown to sanitised HTML. This module holds the two heavy libraries (the parser and the sanitiser) and is reached only
 * through `markdownLoader`, so that they load with the first message that needs them and not with the entry chunk.
 */
export function markdownToHtml(markdown: string): string {
  if (!markdown) return '';

  const rawHtml = marked.parse(markdown, {
    gfm: true,
    breaks: true,
  }) as string;

  // Sanitize HTML to prevent XSS
  return DOMPurify.sanitize(rawHtml);
}
