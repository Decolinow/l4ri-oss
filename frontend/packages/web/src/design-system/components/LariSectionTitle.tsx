import { createContext, useContext } from 'react';
import { Typography } from 'antd';
import type { ReactNode } from 'react';

/** The heading levels a section inside a page can take; level 1 belongs to the page header. */
export type LariHeadingLevel = 2 | 3 | 4 | 5;

/** Level of a section title at this place: 2 under the page title, one deeper inside a titled card or group. */
export const LariHeadingLevelContext = createContext<LariHeadingLevel>(2);

export const nextHeadingLevel = (level: LariHeadingLevel): LariHeadingLevel => Math.min(level + 1, 5) as LariHeadingLevel;

/** A compact title of a section in a drawer, tab or dialog. The level follows the page outline and never changes the size. */
export function LariSectionTitle({ id, className, children }: { id?: string; className?: string; children: ReactNode }) {
  const level = useContext(LariHeadingLevelContext);
  return (
    <Typography.Title id={id} level={level} className={['lari-section-title', className].filter(Boolean).join(' ')}>
      {children}
    </Typography.Title>
  );
}
