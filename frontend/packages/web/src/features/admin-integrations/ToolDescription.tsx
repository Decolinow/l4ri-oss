import React, { useState } from 'react';
import { Button, Typography } from 'antd';
import { t } from '../../i18n';

/** A description longer than this many characters or lines gets a "Show more" toggle. */
const COLLAPSE_AFTER_CHARACTERS = 200;
const COLLAPSE_AFTER_LINES = 3;

/**
 * A tool description as an MCP server sent it, for display: Markdown heading markers ("## Usage") and emphasis markers are
 * removed and runs of blank lines collapse, so vendor Markdown never shows up as symbols. The stored description is not changed.
 */
export function plainToolDescription(text: string | null | undefined): string {
  if (!text) return '';
  return text
    .replace(/\r\n/g, '\n')
    .split('\n')
    .map((line) => line.replace(/^\s{0,3}#{1,6}\s+/, '').replace(/\s+#+\s*$/, '').replace(/(\*\*|__)(.+?)\1/g, '$2'))
    .join('\n')
    .replace(/\n{3,}/g, '\n\n')
    .trim();
}

/**
 * The description of a discovered tool: three lines, then "Show more" when there is more. Long vendor text never makes one card
 * several times taller than the next.
 */
export function ToolDescription({ text }: { text: string | null | undefined }) {
  const [expanded, setExpanded] = useState(false);
  const plain = plainToolDescription(text);
  if (!plain) return null;
  const collapsible = plain.length > COLLAPSE_AFTER_CHARACTERS || plain.split('\n').length > COLLAPSE_AFTER_LINES;
  const textClass = ['lari-tool-description', collapsible && !expanded ? 'lari-tool-description--collapsed' : ''].filter(Boolean).join(' ');
  return (
    <div className="lari-tool-description-wrap">
      <Typography.Text type="secondary" className={textClass}>{plain}</Typography.Text>
      {collapsible ? (
        <Button type="link" size="small" className="lari-tool-description__toggle" aria-expanded={expanded} onClick={() => setExpanded((open) => !open)}>
          {expanded ? t('Show less') : t('Show more')}
        </Button>
      ) : null}
    </div>
  );
}
