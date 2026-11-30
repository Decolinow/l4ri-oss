import React, { ReactNode, useState } from 'react';
import { Collapse, Tag } from 'antd';
import { ChevronDown } from 'lucide-react';
import { LariBadgeCount } from './LariBadgeCount';
import { LariStatusTag } from './LariStatusTag';

export interface LariExpandableCardProps {
  title: ReactNode;
  subtitle?: ReactNode;
  icon?: ReactNode;
  badge?: ReactNode;
  status?: ReactNode;
  extra?: ReactNode;
  children: ReactNode;
  open?: boolean;
  defaultOpen?: boolean;
  onOpenChange?: (open: boolean) => void;
  className?: string;
}

export function LariExpandableCard({ title, subtitle, icon, badge, status, extra, children, open, defaultOpen = false, onOpenChange, className }: LariExpandableCardProps) {
  const [internalOpen, setInternalOpen] = useState(defaultOpen);
  const isOpen = open ?? internalOpen;
  const setOpen = (next: boolean) => { if (open === undefined) setInternalOpen(next); onOpenChange?.(next); };
  return (
    <Collapse
      className={['lari-expandable-card', className].filter(Boolean).join(' ')}
      activeKey={isOpen ? ['content'] : []}
      onChange={(keys) => setOpen((Array.isArray(keys) ? keys : [keys]).includes('content'))}
      expandIcon={() => null}
      items={[{
        key: 'content',
        label: (
          <div className="lari-expandable-card__header">
            {icon && <span className="lari-expandable-card__icon">{icon}</span>}
            <span className="lari-expandable-card__identity"><strong>{title}</strong>{subtitle && <>{' '}<small>{subtitle}</small></>}</span>
            {status !== undefined && status !== null && status !== '' && (typeof status === 'string' ? <LariStatusTag status={status} /> : status)}
            {badge !== undefined && badge !== null && badge !== '' && (typeof badge === 'number' ? <LariBadgeCount count={badge} /> : <Tag>{badge}</Tag>)}
            {extra && <span className="lari-expandable-card__extra">{extra}</span>}
            <span className={`lari-expandable-card__chevron${isOpen ? ' lari-expandable-card__chevron--open' : ''}`} aria-hidden="true">
              <ChevronDown size={15} />
            </span>
          </div>
        ),
        children,
      }]}
    />
  );
}
