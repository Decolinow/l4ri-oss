import { ReactNode } from 'react';

export interface LariTechnicalDetailsProps {
  /** The configuration keys, ids or raw values an operator needs; people who only use the screen never have to read them. */
  children: ReactNode;
  /** Defaults to "Technical details". */
  summary?: string;
  className?: string;
}

/**
 * Machine text (a configuration key, an id, a raw value) kept out of the sentence that tells the person what to do. The
 * sentence says it in words; this closed disclosure holds the key for the operator who needs it.
 */
export function LariTechnicalDetails({ children, summary = 'Technical details', className }: LariTechnicalDetailsProps) {
  return (
    <details className={['lari-technical-details', className].filter(Boolean).join(' ')}>
      <summary>{summary}</summary>
      <div className="lari-technical-details__body">{children}</div>
    </details>
  );
}
