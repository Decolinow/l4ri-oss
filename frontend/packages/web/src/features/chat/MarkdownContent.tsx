import React from 'react';
import { markdownToHtml } from '../../utils/formatting';

// Streaming updates re-render a message frequently (each token, each tool
// event), but most of those re-renders don't touch this particular piece of
// markdown. Without memoizing, `markdownToHtml` re-parses on every one of
// those unrelated re-renders and dangerouslySetInnerHTML's underlying
// `element.innerHTML = ...` assignment unconditionally destroys and
// recreates its child nodes even when handed byte-identical HTML — so any
// element reference a test (or anything else) captured earlier can go stale
// without the visible text ever having changed. Memoizing on the raw
// markdown string keeps the DOM node stable across renders where the
// content didn't actually change.
export const MarkdownContent = React.memo(function MarkdownContent({
  markdown,
}: {
  markdown: string;
}) {
  const html = React.useMemo(() => markdownToHtml(markdown), [markdown]);
  return (
    <div className="message__content" dangerouslySetInnerHTML={{ __html: html }} />
  );
});
