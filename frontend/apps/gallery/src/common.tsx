import React from 'react';
export const Block = ({ title, note, children }: { title: string; note?: string; children: React.ReactNode }) => (
  <section className="gallery-util-margin-bottom-32px-57311fb" >
    <div className="gallery-util-font-family-monospace-3557948 gallery-util-font-size-12px-11fcdc5 gallery-util-opacity-0-65-3d07a7c gallery-util-margin-bottom-8px-16949d4 gallery-util-border-bottom-1px-dashed-currentcolor-549ef99 gallery-util-padding-bottom-4px-4c911d4" >{title}{note ? ` - ${note}` : ''}</div>
    {children}
  </section>
);
export const LONG = 'Quarterly governance review of tenant-scoped retrieval augmented generation pipelines with an exceptionally long unbroken-ish description that must wrap or truncate gracefully inside narrow containers without breaking layout';
export const LONGWORD = 'ThisIsAnExtremelyLongUnbrokenIdentifierWithoutAnySpacesToTestOverflowBehaviourInContainers_0123456789_abcdefghijklmnopqrstuvwxyz';
export type Row = { id: string; name: string; owner: string; status: 'active' | 'paused' | 'error'; cost: number; updated: string };
export const rows: Row[] = Array.from({ length: 23 }, (_, i) => ({
  id: `r${i}`,
  name: i === 3 ? LONG : i === 5 ? LONGWORD : `Support agent ${i + 1}`,
  owner: ['ada.admin', 'ben.kim', 'cy.lee', 'dee.ray'][i % 4],
  status: (['active', 'paused', 'error'] as const)[i % 3],
  cost: Math.round((i * 37.31 + 12.5) * 100) / 100,
  updated: `2026-11-${String(1 + (i % 17)).padStart(2, '0')} 1${i % 10}:2${i % 6}`,
}));
