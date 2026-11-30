import type { ReactNode } from 'react';
import { Tooltip } from 'antd';

/** The widths and line counts a clamped cell can use (each has a rule in the stylesheet; the package forbids inline styles). */
export type LariClampWidth = 180 | 220 | 340 | 360 | 420;
export type LariClampLines = 1 | 2 | 3;

/**
 * Free text in a table cell that may be long: it wraps up to `lines` lines inside `maxWidth` pixels and is cut with an ellipsis after
 * that, with the full text in a tooltip. A long description therefore never widens its column (and the table never scrolls sideways
 * because of it). Renders "—" for an empty value.
 */
export function LariClampedText({
  text,
  lines = 2,
  maxWidth = 340,
  children,
}: {
  text?: string | null;
  lines?: LariClampLines;
  maxWidth?: LariClampWidth;
  /** Optional rendered content when it differs from the plain text (the plain text is still the tooltip). */
  children?: ReactNode;
}) {
  if (!text) return <>—</>;
  return (
    <Tooltip title={<span className="lari-u-white-space-pre-wrap lari-u-overflow-wrap-anywhere">{text}</span>}>
      <span className={`lari-clamped lari-clamped--lines-${lines} lari-clamped--w${maxWidth}`}>{children ?? text}</span>
    </Tooltip>
  );
}
