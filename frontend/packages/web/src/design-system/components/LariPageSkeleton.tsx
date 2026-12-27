import { Skeleton } from 'antd';
import './LariPageSkeleton.css';

export interface LariPageSkeletonProps {
  /** Accessible name of the busy region, for example "Loading campaigns". */
  label: string;
  /** Number of placeholder lines under the title. Default 3. */
  rows?: number;
  /** Draws a border and padding around the placeholder, for the body of a card. */
  card?: boolean;
}

/**
 * What a screen shows while its data is on the way: the shape of the page instead of a spinner or a line of text. The busy
 * region and its name are there from the first frame, so screen readers and tests find it at once; the drawing itself appears
 * after 150 ms. Use `LariLoader` for a centred mark and `LariSkeleton` for the rows of a table body.
 */
export function LariPageSkeleton({ label, rows = 3, card = false }: LariPageSkeletonProps) {
  return (
    <div
      role="status"
      aria-busy="true"
      aria-label={label}
      className={card ? 'lari-page-skeleton lari-page-skeleton--card' : 'lari-page-skeleton'}
      data-testid="page-skeleton"
    >
      <div aria-hidden="true"><Skeleton active title paragraph={{ rows }} /></div>
    </div>
  );
}
