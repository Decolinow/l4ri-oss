import { useState } from 'react';
import { Button, Tooltip } from 'antd';
import { CheckOutlined, CopyOutlined } from '@ant-design/icons';
import { t } from '../../i18n';

export interface LariCopyChipProps {
  /** The machine value (a tool id, a run id). It is copied as is and never breaks in the middle of a token. */
  value: string;
  /** What is printed when it is not the whole value (a shortened id); the tooltip and the copy keep the full value. */
  display?: string;
  /** What the value is, for the accessible name ("tool id"). */
  label: string;
  className?: string;
}

/**
 * A raw identifier shown as a small monospace chip with a copy control. Friendly names carry the screen; the id stays one
 * click away for the operator who needs it.
 */
export function LariCopyChip({ value, label, className, display }: LariCopyChipProps) {
  const [copied, setCopied] = useState(false);
  const copy = async () => {
    try {
      await navigator.clipboard?.writeText(value);
      setCopied(true);
      window.setTimeout(() => setCopied(false), 1500);
    } catch {
      setCopied(false);
    }
  };
  return (
    <span className={['lari-copy-chip', className].filter(Boolean).join(' ')}>
      <Tooltip title={value}><code className="lari-copy-chip__value">{display ?? value}</code></Tooltip>
      <Button
        type="text"
        size="small"
        icon={copied ? <CheckOutlined aria-hidden /> : <CopyOutlined aria-hidden />}
        aria-label={t('Copy {label}', { label })}
        onClick={copy}
      />
    </span>
  );
}
