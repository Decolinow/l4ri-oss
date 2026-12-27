import React, { useMemo, useState } from 'react';
import { Button, Card } from 'antd';
import { Check, Copy } from 'lucide-react';
import { t } from '../../i18n';

/** A block longer than this many lines shows its first lines and a "Show all" toggle (the CSS caps the collapsed height to match). */
export const CODE_BLOCK_COLLAPSED_LINES = 12;

export function LariCodeBlock({ code, label, className }: { code: string; label?: React.ReactNode; className?: string }) {
  const [copied, setCopied] = useState(false);
  const [expanded, setExpanded] = useState(false);
  const lineCount = useMemo(() => code.split('\n').length, [code]);
  const collapsible = lineCount > CODE_BLOCK_COLLAPSED_LINES;
  const copy = async () => {
    try { await navigator.clipboard.writeText(code); setCopied(true); setTimeout(() => setCopied(false), 1200); } catch { /* clipboard is optional in embedded browsers */ }
  };
  const preClass = collapsible ? (expanded ? 'lari-code-block__pre--expanded' : 'lari-code-block__pre--collapsed') : undefined;
  return (
    <Card
      className={['lari-code-block', className].filter(Boolean).join(' ')}
      size="small"
      title={label}
      extra={<Button type="text" size="small" aria-label={t('Copy code')} icon={copied ? <Check size={14} /> : <Copy size={14} />} onClick={() => void copy()} />}
    >
      <pre className={preClass}>{code}</pre>
      {collapsible ? (
        <Button
          type="text"
          size="small"
          className="lari-code-block__toggle"
          aria-expanded={expanded}
          onClick={() => setExpanded((open) => !open)}
        >
          {expanded ? t('Show less') : t('Show all {count} lines', { count: lineCount })}
        </Button>
      ) : null}
    </Card>
  );
}
