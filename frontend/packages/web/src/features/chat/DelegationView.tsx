import React, { useState } from 'react';
import { CheckCircle2, GitBranch, Loader2, AlertCircle } from 'lucide-react';
import { ChatTimelineItem, ToolCall } from '../../types';
import { MarkdownContent } from './MarkdownContent';
import { ToolCallView } from './ToolCallView';
import { LariExpandableCard } from '../../design-system/components/LariExpandableCard';
import { LariStatusTag } from '../../design-system/components/LariStatusTag';

const orderedDelegationChildren = (item: ChatTimelineItem): ChatTimelineItem[] => {
  const children = [...(item.children || [])];

  // Compatibility with messages built before delegated output became a
  // sequence-aware child item. Only use the aggregate when no child content
  // exists, otherwise it would be rendered twice.
  if (item.content && !children.some((child) => child.kind === 'content')) {
    children.push({
      id: `${item.id}-content`,
      kind: 'content',
      sequence: item.sequence,
      content: item.content,
    });
  }

  const ordered = children
    .map((child, index) => ({ child, index }))
    .sort((left, right) => left.child.sequence - right.child.sequence || left.index - right.index)
    .map(({ child }) => child);

  // Consecutive output deltas are kept as separate state items so an event
  // that arrives late can still be inserted at its true sequence. Merge only
  // at render time to avoid showing one Markdown block per token.
  return ordered.reduce<ChatTimelineItem[]>((result, child) => {
    const previous = result[result.length - 1];
    if (previous?.kind === 'content' && child.kind === 'content') {
      result[result.length - 1] = {
        ...previous,
        content: `${previous.content || ''}${child.content || ''}`,
      };
    } else {
      result.push(child);
    }
    return result;
  }, []);
};

/**
 * Renders one delegation card's own nested timeline (`item.children`):
 * the delegated agent's own tool calls as `ToolCallView` cards and any
 * further delegation it started as its own nested `DelegationView`,
 * recursively -- a multi-level delegation chain reads as an actual tree
 * instead of every level's activity flattening
 * into one sibling list.
 */
export const DelegationView = ({
  item,
  isStreaming,
  toolCalls,
  onApproveTool,
}: {
  item: ChatTimelineItem;
  isStreaming: boolean;
  toolCalls: ToolCall[];
  onApproveTool: (tool: ToolCall, approved: boolean) => void;
}) => {
  const [isOpen, setIsOpen] = useState(true);
  const failed = item.status === 'failed';

  const orderedChildren = orderedDelegationChildren(item);

  return (
    <LariExpandableCard className={`delegation-card delegation-card--${item.status || 'running'}`} title={item.agentName || 'Specialist agent'} subtitle="Delegated agent" icon={failed ? <AlertCircle size={16} /> : item.status === 'completed' ? <CheckCircle2 size={16} /> : <Loader2 size={16} className="spin" />} status={<LariStatusTag status={isStreaming ? 'running' : failed ? 'failed' : 'completed'} labels={{ running: 'Working' }} />} open={isOpen} onOpenChange={setIsOpen}>
      {!!item.content || !!item.children?.length ? (
        <div className="delegation-card__details">
          {orderedChildren.map((child, index) => {
            if (child.kind === 'content') {
              return (
                <React.Fragment key={child.id}>
                  {index === 0 || orderedChildren[index - 1]?.kind !== 'content' ? (
                    <div className="delegation-card__details-label">
                      <GitBranch size={13} />
                      Agent activity
                    </div>
                  ) : null}
                  <MarkdownContent markdown={child.content || ''} />
                </React.Fragment>
              );
            }

            if (child.kind === 'delegation') {
              return (
                <DelegationView
                  key={child.id}
                  item={child}
                  isStreaming={isStreaming && child.status === 'running'}
                  toolCalls={toolCalls}
                  onApproveTool={onApproveTool}
                />
              );
            }

            const tool = toolCalls.find((candidate) => candidate.id === child.toolCallId);
            return tool ? (
              <ToolCallView
                key={child.id}
                tool={tool}
                onApprove={(approved) => onApproveTool(tool, approved)}
              />
            ) : null;
          })}
        </div>
      ) : null}
    </LariExpandableCard>
  );
};
