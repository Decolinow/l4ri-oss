import { useState } from 'react';
import { Button, Tooltip } from 'antd';
import { CheckOutlined, CopyOutlined } from '@ant-design/icons';

export interface LariCopyChipProps {
  /** The machine value (a tool id, a run id). It is copied as is and never breaks in the middle of a token. */
  value: string;
  /** What the value is, for the accessible name ("tool id"). */
  label: string;
  className?: string;
}

/**
 * A raw identifier shown as a small monospace chip with a copy control. Friendly names carry the screen; the id stays one
 * click away for the operator who needs it.
 */
export function LariCopyChip({ value, label, className }: LariCopyChipProps) {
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
      <Tooltip title={value}><code className="lari-copy-chip__value">{value}</code></Tooltip>
      <Button
        type="text"
        size="small"
        icon={copied ? <CheckOutlined /> : <CopyOutlined />}
        aria-label={`Copy ${label}`}
        onClick={copy}
      />
    </span>
  );
}
