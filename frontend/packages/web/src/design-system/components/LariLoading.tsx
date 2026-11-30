import { LariLoader } from './LariLoader';

export interface LariLoadingProps {
  label: string;
  /** Kept for source compatibility; the layout now belongs to the loader variant. */
  className?: string;
  ariaLabel?: string;
}

/**
 * Page loader with a visible label. It renders the Lari mark animation (`LariLoader`, variant `page`),
 * shown at once because callers mount it only while their data is pending. New code should use `LariLoader`.
 */
export function LariLoading({ label }: LariLoadingProps) {
  return <LariLoader variant="page" label={label} delayMs={0} />;
}
