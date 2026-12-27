import React, { useEffect, useRef, useState } from 'react';
import { Brain } from 'lucide-react';
import { ChatTimelineItem } from '../../types';
import { LariExpandableCard } from '../../design-system/components/LariExpandableCard';
import { LariStatusTag } from '../../design-system/components/LariStatusTag';
import { MarkdownContent } from './MarkdownContent';
import { t } from '../../i18n';

export const ThinkingView = ({ item, isStreaming, defaultOpen = true, collapseOnComplete = true }: {
  item: ChatTimelineItem;
  isStreaming: boolean;
  defaultOpen?: boolean;
  collapseOnComplete?: boolean;
}) => {
  const [isOpen, setIsOpen] = useState(defaultOpen);
  const userToggledRef = useRef(false);
  useEffect(() => {
    if (collapseOnComplete && !isStreaming && !userToggledRef.current) setIsOpen(false);
  }, [collapseOnComplete, isStreaming]);
  const toggle = (open: boolean) => { userToggledRef.current = true; setIsOpen(open); };
  return <LariExpandableCard className={isStreaming ? 'reasoning-card reasoning-card--streaming' : 'reasoning-card'} title={t('Thinking')} subtitle={t('Thought process')} icon={<Brain size={16} />} status={<LariStatusTag status={isStreaming ? 'running' : 'completed'} labels={{ running: t('Live'), completed: t('Complete') }} />} open={isOpen} onOpenChange={toggle}>
    {!!item.content && <div className="reasoning-card__details" role="region" aria-label={t('Thought process')}><MarkdownContent markdown={item.content} /></div>}
    {isStreaming && <span className="thinking-dots thinking-dots--reasoning" aria-label={t('Reasoning in progress')} role="status"><span /><span /><span /></span>}
  </LariExpandableCard>;
};
