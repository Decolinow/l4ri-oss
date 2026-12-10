import { ReactNode } from 'react';

export interface LariMetricGridProps {
  /** `LariMetricCard`s (or any card): they share the row in equal widths and one height. */
  children: ReactNode;
  className?: string;
  /** Accessible name of the group when the cards are a labelled set. */
  'aria-label'?: string;
}

/**
 * The layout of a row of metric cards. The cards fill the row in equal widths (four across on a wide container, two by two on a
 * medium one, one per line on a phone) and stretch to the height of the tallest, so a row never ends in a gap on the right
 * and no card is shorter than its neighbour. The breakpoints follow the width of the grid's own container, not the window, so
 * the same grid works in a page, a docked panel or a drawer.
 */
export function LariMetricGrid({ children, className, 'aria-label': ariaLabel }: LariMetricGridProps) {
  return (
    <div className={['lari-metric-grid', className].filter(Boolean).join(' ')} role={ariaLabel ? 'group' : undefined} aria-label={ariaLabel}>
      <div className="lari-metric-grid__cells">{children}</div>
    </div>
  );
}

export interface LariCardGridProps {
  children: ReactNode;
  className?: string;
}

/** A row of two or three panels: they share the row in equal widths, stretch to one height and stack when the width is short. */
export function LariCardGrid({ children, className }: LariCardGridProps) {
  return <div className={['lari-card-grid', className].filter(Boolean).join(' ')}>{children}</div>;
}
