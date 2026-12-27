import React from 'react';
import { getMarkdownRenderer, loadMarkdownRenderer } from '../../utils/markdownLoader';
import { t } from '../../i18n';

// Streaming updates re-render a message frequently (each token, each tool
// event), but most of those re-renders don't touch this particular piece of
// markdown. Without memoizing, the markdown re-parses on every one of
// those unrelated re-renders and dangerouslySetInnerHTML's underlying
// `element.innerHTML = ...` assignment unconditionally destroys and
// recreates its child nodes even when handed byte-identical HTML — so any
// element reference a test (or anything else) captured earlier can go stale
// without the visible text ever having changed. Memoizing on the raw
// markdown string keeps the DOM node stable across renders where the
// content didn't actually change.
//
// The parser and the sanitiser are loaded on first use (they are not part of the entry chunk). Until they arrive, which is
// one short request for the first message of a visit, the text is shown as plain text with its line breaks.
export const MarkdownContent = React.memo(function MarkdownContent({
  markdown,
}: {
  markdown: string;
}) {
  const [renderer, setRenderer] = React.useState(getMarkdownRenderer);
  React.useEffect(() => {
    if (renderer) return undefined;
    let cancelled = false;
    loadMarkdownRenderer().then((loaded) => {
      if (!cancelled) setRenderer(() => loaded);
    }).catch(() => undefined);
    return () => {
      cancelled = true;
    };
  }, [renderer]);

  const html = React.useMemo(() => (renderer ? renderer(markdown) : null), [markdown, renderer]);
  // The copy buttons are part of the rendered HTML, so one listener on the container answers all of them.
  const copyCode = async (event: React.MouseEvent<HTMLDivElement>) => {
    const button = (event.target as HTMLElement).closest('button[data-copy-code]');
    const code = button?.parentElement?.querySelector('pre > code')?.textContent;
    if (!button || code === undefined || code === null) return;
    try {
      await navigator.clipboard.writeText(code);
      button.textContent = t('Copied');
      window.setTimeout(() => { button.textContent = t('Copy'); }, 1200);
    } catch {
      // The clipboard can be unavailable in an embedded browser: the code stays selectable text.
    }
  };
  if (html === null) {
    return <div className="message__content message__content--plain">{markdown}</div>;
  }
  return (
    <div className="message__content" onClick={copyCode} dangerouslySetInnerHTML={{ __html: html }} />
  );
});
