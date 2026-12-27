import React, { useEffect, useId, useState } from 'react';
import './LariLoader.css';
import { t } from '../../i18n';

/**
 * The one loading indicator of the application: the Lari mark (the rounded square with the "L"
 * stroke and the spark) drawing itself, with a soft glow and a thin arc travelling around it.
 *
 * - `screen`: fills the viewport; the bootstrap of the app, before any shell exists.
 * - `page`: centred in the content area of a page or tab, with a minimum height so the layout does not jump.
 * - `inline`: the small mark next to text, for refresh actions and table captions.
 *
 * The animation is CSS only (transform, opacity, stroke-dashoffset). With `prefers-reduced-motion`
 * the mark is static and only breathes in opacity.
 */
export type LariLoaderVariant = 'screen' | 'page' | 'inline';

export interface LariLoaderProps {
  variant?: LariLoaderVariant;
  /** Visible text next to or under the mark. Also the accessible name when `hiddenLabel` is omitted. */
  label?: string;
  /** Accessible name announced to assistive technology when no visible `label` is shown. Defaults to "Loading". */
  hiddenLabel?: string;
  /** Wait this long before showing the mark, so a fast load never flashes a loader. Default 150 ms; 0 shows it at once. */
  delayMs?: number;
  className?: string;
}

export const DEFAULT_LOADER_DELAY_MS = 150;

/** True once `active` has stayed true for `delayMs`; false again as soon as it turns false. */
export function useDelayedVisible(active: boolean, delayMs: number = DEFAULT_LOADER_DELAY_MS): boolean {
  const [elapsed, setElapsed] = useState(false);
  useEffect(() => {
    if (!active) {
      setElapsed(false);
      return undefined;
    }
    if (delayMs <= 0) {
      setElapsed(true);
      return undefined;
    }
    const timer = window.setTimeout(() => setElapsed(true), delayMs);
    return () => window.clearTimeout(timer);
  }, [active, delayMs]);
  return active && (delayMs <= 0 || elapsed);
}

function usePrefersReducedMotion(): boolean {
  const [reduced, setReduced] = useState(() => (
    typeof window !== 'undefined' && window.matchMedia?.('(prefers-reduced-motion: reduce)')?.matches === true
  ));
  useEffect(() => {
    const query = window.matchMedia?.('(prefers-reduced-motion: reduce)');
    if (!query?.addEventListener) return undefined;
    const onChange = (event: MediaQueryListEvent) => setReduced(event.matches);
    query.addEventListener('change', onChange);
    return () => query.removeEventListener('change', onChange);
  }, []);
  return reduced;
}

/** The animated mark. The same geometry is inlined in the pre-React splash of the host page. */
export function LariMark({ className }: { className?: string }) {
  const id = useId().replace(/:/g, '');
  const fill = `${id}-fill`;
  const stroke = `${id}-stroke`;
  const ring = `${id}-ring`;
  const halo = `${id}-halo`;
  return (
    <svg className={className} viewBox="-3 -4 72 72" aria-hidden="true" focusable="false">
      <defs>
        <linearGradient id={fill} x1="10" y1="8" x2="58" y2="57" gradientUnits="userSpaceOnUse">
          <stop stopColor="#8B7AF8" />
          <stop offset="0.56" stopColor="#6957EF" />
          <stop offset="1" stopColor="#27BED0" />
        </linearGradient>
        <linearGradient id={stroke} x1="23" y1="17" x2="44" y2="46" gradientUnits="userSpaceOnUse">
          <stop stopColor="#FFFFFF" />
          <stop offset="1" stopColor="#D9D5FF" />
        </linearGradient>
        <linearGradient id={ring} x1="0" y1="0" x2="66" y2="64" gradientUnits="userSpaceOnUse">
          <stop stopColor="#8B7AF8" />
          <stop offset="1" stopColor="#27BED0" />
        </linearGradient>
        <radialGradient id={halo} cx="33" cy="32" r="33" gradientUnits="userSpaceOnUse">
          <stop offset="0.55" stopColor="#8B7AF8" stopOpacity="0.75" />
          <stop offset="1" stopColor="#27BED0" stopOpacity="0" />
        </radialGradient>
      </defs>
      <circle className="lari-mark__glow" cx="33" cy="32" r="33" fill={`url(#${halo})`} />
      <circle className="lari-mark__track" cx="33" cy="32" r="34" fill="none" strokeWidth="1.5" />
      <circle className="lari-mark__arc" cx="33" cy="32" r="34" fill="none" strokeWidth="2" strokeLinecap="round" pathLength="100" stroke={`url(#${ring})`} />
      <rect className="lari-mark__tile" x="7" y="6" width="52" height="52" rx="17" fill={`url(#${fill})`} />
      <path className="lari-mark__l" d="M23 18V37.5C23 42.1944 26.8056 46 31.5 46H44" fill="none" stroke={`url(#${stroke})`} strokeWidth="6" strokeLinecap="round" strokeLinejoin="round" pathLength="1" />
      <path className="lari-mark__spark" d="M42.5 17.5L43.874 21.126L47.5 22.5L43.874 23.874L42.5 27.5L41.126 23.874L37.5 22.5L41.126 21.126L42.5 17.5Z" fill="#FFFFFF" />
    </svg>
  );
}

export function LariLoader({
  variant = 'page',
  label,
  hiddenLabel = t('Loading'),
  delayMs = DEFAULT_LOADER_DELAY_MS,
  className,
}: LariLoaderProps) {
  const visible = useDelayedVisible(true, delayMs);
  const reduced = usePrefersReducedMotion();
  const classes = [
    'lari-loader',
    `lari-loader--${variant}`,
    reduced ? 'lari-loader--reduced-motion' : '',
    visible ? '' : 'lari-loader--pending',
    className ?? '',
  ].filter(Boolean).join(' ');
  const Tag = variant === 'inline' ? 'span' : 'div';
  return (
    <Tag className={classes} role="status" aria-live="polite" aria-busy="true">
      {visible && (
        <>
          <LariMark className="lari-loader__mark" />
          {label
            ? <span className="lari-loader__label">{label}</span>
            : <span className="sr-only">{hiddenLabel}</span>}
        </>
      )}
    </Tag>
  );
}

export interface LariLoaderGateProps extends Omit<LariLoaderProps, 'variant'> {
  loading: boolean;
  variant?: LariLoaderVariant;
  children: React.ReactNode;
}

/** The common pattern: the loader while `loading`, the content afterwards. */
export function LariLoaderGate({ loading, children, ...loader }: LariLoaderGateProps) {
  return loading ? <LariLoader {...loader} /> : <>{children}</>;
}

export interface LariSkeletonProps {
  /** Number of placeholder lines. Default 4. */
  rows?: number;
  label?: string;
  className?: string;
}

/** Cheap placeholder bars for a table or card body while its data loads. */
export function LariSkeleton({ rows = 4, label = t('Loading'), className }: LariSkeletonProps) {
  return (
    <div className={['lari-skeleton', className ?? ''].filter(Boolean).join(' ')} role="status" aria-busy="true" aria-live="polite">
      <span className="sr-only">{label}</span>
      {Array.from({ length: rows }, (_, index) => (
        <span key={index} className="lari-skeleton__row" aria-hidden="true" />
      ))}
    </div>
  );
}
