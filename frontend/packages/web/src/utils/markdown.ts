import { marked } from 'marked';
import DOMPurify from 'dompurify';
import { t } from '../i18n';

/**
 * The elements a chat answer may use. Everything else is dropped, text kept: no form, input, button, select, textarea,
 * style, link, iframe, object, embed, media or svg, because model output can carry text from a web page or a document
 * that an attacker wrote, and those elements fetch a remote URL on render or draw a fake prompt over the page.
 * `img` stays in the list only so that an inline `data:image` picture survives; a remote one is replaced below.
 */
const ALLOWED_TAGS = [
  'a', 'abbr', 'b', 'blockquote', 'br', 'caption', 'code', 'del', 'details', 'div', 'em', 'h1', 'h2', 'h3', 'h4', 'h5', 'h6',
  'hr', 'i', 'img', 'kbd', 'li', 'mark', 'ol', 'p', 'pre', 's', 'span', 'strong', 'sub', 'summary', 'sup', 'table', 'tbody',
  'td', 'tfoot', 'th', 'thead', 'tr', 'ul',
];
const ALLOWED_ATTR = ['href', 'title', 'alt', 'src', 'class', 'colspan', 'rowspan', 'align', 'start'];
/** Links: http, https, mailto, tel, relative and fragment references. Nothing that runs script or carries a document. */
const ALLOWED_URI_REGEXP = /^(?:(?:https?|mailto|tel):|[^a-z]|[a-z+.-]+(?:[^a-z+.\-:]|$))/i;
const INLINE_IMAGE = /^data:image\/(?:png|jpe?g|gif|webp);base64,[a-z0-9+/=]+$/i;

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
  const host = document.createElement('div');
  const sanitised = DOMPurify.sanitize(rawHtml, {
    ALLOWED_TAGS,
    ALLOWED_ATTR,
    ALLOWED_URI_REGEXP,
    ALLOW_DATA_ATTR: false,
    RETURN_DOM_FRAGMENT: true,
  });
  if (sanitised) host.append(sanitised);

  // A picture that points at a remote host would be fetched when the answer renders, carrying whatever the model put in
  // the URL to that host without a click. It becomes its alt text; only an inline data image stays.
  host.querySelectorAll('img').forEach((image) => {
    if (INLINE_IMAGE.test(image.getAttribute('src') ?? '')) return;
    image.replaceWith(document.createTextNode(image.getAttribute('alt') ?? ''));
  });

  // A class of the application's own stylesheet can lay an element over the page, so only the code language stays.
  host.querySelectorAll('[class]').forEach((element) => {
    const languages = [...element.classList].filter((name) => name.startsWith('language-'));
    if (languages.length) element.setAttribute('class', languages.join(' '));
    else element.removeAttribute('class');
  });

  // A link leaves the conversation where it is and hands the other page nothing of this one.
  host.querySelectorAll('a[href]').forEach((link) => {
    if (link.getAttribute('href')?.startsWith('#')) return;
    link.setAttribute('target', '_blank');
    link.setAttribute('rel', 'noopener noreferrer');
  });
  host.querySelectorAll('pre > code').forEach((code) => {
    const block = document.createElement('div');
    block.className = 'message-code';
    const copy = document.createElement('button');
    copy.type = 'button';
    copy.className = 'message-code__copy';
    copy.setAttribute('data-copy-code', '');
    copy.setAttribute('aria-label', t('Copy code'));
    copy.textContent = t('Copy');
    const pre = code.parentElement!;
    pre.replaceWith(block);
    block.append(copy, pre);
  });
  return host.innerHTML;
}
