import React, { useEffect, useState } from 'react';
import { Check, Copy } from 'lucide-react';
import { t } from '../../i18n';

/** Copies the text of an answer; the icon and the name say so for a moment. */
export function CopyAnswerButton({ text }: { text: string }) {
  const [copied, setCopied] = useState(false);
  useEffect(() => {
    if (!copied) return undefined;
    const timer = window.setTimeout(() => setCopied(false), 2000);
    return () => window.clearTimeout(timer);
  }, [copied]);
  const label = copied ? t('Copied') : t('Copy answer');
  const copy = async () => {
    try {
      await navigator.clipboard.writeText(text);
      setCopied(true);
    } catch {
      // The clipboard can be unavailable in an embedded browser: the answer stays selectable text.
    }
  };
  return (
    <button type="button" className="icon-button message__tool" aria-label={label} title={label} onClick={() => void copy()}>
      {copied ? <Check size={15} aria-hidden /> : <Copy size={15} aria-hidden />}
    </button>
  );
}
