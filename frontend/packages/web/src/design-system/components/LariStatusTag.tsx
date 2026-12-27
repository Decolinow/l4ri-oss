import React, { forwardRef } from 'react';
import { Tag } from 'antd';
import { humanize, statusTone, type LariStatusTone } from '../../utils/labels';
import { t } from '../../i18n';

export interface LariStatusTagProps extends Omit<React.HTMLAttributes<HTMLSpanElement>, 'children' | 'color'> {
  /** The raw status value, such as `NotDiscovered` or `pending_approval`. Always rendered as text. */
  status: string;
  /** Forces the tone; otherwise `toneMap`, then `statusTone(status)`. */
  tone?: LariStatusTone;
  /** Display text per status value (raw or normalised); a missing entry falls back to `humanize(status)`. */
  labels?: Readonly<Record<string, string>>;
  /** Tone per status value for domain enums; values it does not list use `statusTone`. */
  toneMap?: Readonly<Record<string, LariStatusTone>>;
  icon?: React.ReactNode;
  className?: string;
  /** Makes the tag focusable (with an `aria-label`) when a tooltip is its only way to show more. */
  'data-testid'?: string;
}

/**
 * The five tones of the product. Feature code never picks an antd tag colour (`<Tag color="green">`): a status goes
 * through `LariStatusTag` and a plain category or kind is a plain `<Tag>`, which is neutral.
 */

/** antd status colours: they keep the `ant-tag-<colour>` classes and the theme's tag contrast overrides. */
const TONE_COLOR: Record<LariStatusTone, string | undefined> = {
  success: 'success',
  info: 'processing',
  warning: 'warning',
  error: 'error',
  neutral: undefined,
};

function normalise(value: string): string {
  return value.toLowerCase().replace(/[^\p{L}\p{N}]/gu, '');
}

function lookup<T>(map: Readonly<Record<string, T>> | undefined, status: string): T | undefined {
  if (!map) return undefined;
  if (Object.prototype.hasOwnProperty.call(map, status)) return map[status];
  const key = normalise(status);
  const match = Object.keys(map).find((candidate) => normalise(candidate) === key);
  return match === undefined ? undefined : map[match];
}

/** A status as coloured text: the same value has the same tone and a readable label on every screen. */
export const LariStatusTag = forwardRef<HTMLSpanElement, LariStatusTagProps>(function LariStatusTag(
  { status, tone, labels, toneMap, icon, className, ...rest },
  ref,
) {
  const resolvedTone = tone ?? lookup(toneMap, status) ?? statusTone(status);
  // Catalog words for known statuses; a label the caller already translated, or an unknown value, passes through.
  const text = t(lookup(labels, status) ?? humanize(status));
  const tagClassName = ['lari-status-tag', className].filter(Boolean).join(' ');
  // The rest props (a tooltip's handlers, tabIndex, aria-label, data-testid) reach the tag so it can be wrapped.
  return (
    <Tag {...rest} ref={ref} color={TONE_COLOR[resolvedTone]} icon={icon} className={tagClassName} data-tone={resolvedTone}>
      {text}
    </Tag>
  );
});
