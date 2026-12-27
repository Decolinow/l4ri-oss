import type { ApprovalValues } from '../../types/chat';
import React, { useState } from 'react';
import { Ban, CheckCircle2, GitBranch, Loader2, AlertCircle, MessageCircleQuestion, ShieldCheck } from 'lucide-react';
import { ChatTimelineItem, ToolCall } from '../../types';
import { MarkdownContent } from './MarkdownContent';
import { ToolCallView } from './ToolCallView';
import { formatToolAnnotation, numberAttachmentSteps } from './toolAnnotation';
import { LariExpandableCard } from '../../design-system/components/LariExpandableCard';
import { LariStatusTag } from '../../design-system/components/LariStatusTag';
import { findDelegationWait, RUN_WAIT_LABELS } from './runWaiting';
import { t, msg } from '../../i18n';
import { agentDisplayName } from '../../utils/agentName';
import { DecisionLink } from './pendingDecisions';

const NO_ASKING_RUNS: ReadonlySet<string> = new Set();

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

const readsAttachment = (tool: ToolCall): boolean =>
  formatToolAnnotation(tool.annotation, tool.arguments, tool.annotationText) === t('Reading the attached file');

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
  askingRunIds = NO_ASKING_RUNS,
  decisionElsewhere = false,
}: {
  item: ChatTimelineItem;
  isStreaming: boolean;
  toolCalls: ToolCall[];
  onApproveTool: (tool: ToolCall, approved: boolean, values?: ApprovalValues) => void;
  /** The runs with an open question, so that the card of the specialist who asked says it waits. */
  askingRunIds?: ReadonlySet<string>;
  /** The message draws the pending decisions itself: the tree starts closed and only points to them. */
  decisionElsewhere?: boolean;
}) => {
  // Until the person opens or closes it, a card that waits for a decision drawn elsewhere stays closed.
  const [chosenOpen, setIsOpen] = useState<boolean>();
  const failed = item.status === 'failed';
  const rejected = item.status === 'rejected';
  const wait = findDelegationWait(item, toolCalls, askingRunIds);

  const isOpen = chosenOpen ?? !(decisionElsewhere && wait === 'pending_approval');
  const orderedChildren = orderedDelegationChildren(item);

  return (
    <LariExpandableCard className={`delegation-card delegation-card--${wait ? 'waiting' : item.status || 'running'}`} title={item.agentName === msg('Delegated agent') ? t(item.agentName) : agentDisplayName(item.agentName) || t('Specialist agent')} subtitle={t('Delegated agent')} icon={wait === 'pending_approval' ? <ShieldCheck size={16} /> : wait ? <MessageCircleQuestion size={16} /> : failed ? <AlertCircle size={16} /> : rejected ? <Ban size={16} /> : item.status === 'completed' ? <CheckCircle2 size={16} /> : <Loader2 size={16} className="spin" />} status={<LariStatusTag status={wait ?? (isStreaming ? 'running' : failed ? 'failed' : rejected ? 'rejected' : 'completed')} labels={{ running: t('Working'), completed: t('Completed'), failed: t('Failed'), rejected: t('Rejected'), ...Object.fromEntries(Object.entries(RUN_WAIT_LABELS).map(([key, value]) => [key, t(value)])) }} />} open={isOpen} onOpenChange={setIsOpen}>
      {!!item.content || !!item.children?.length ? (
        <div className="delegation-card__details">
          {orderedChildren.map((child, index) => {
            if (child.kind === 'content') {
              return (
                <React.Fragment key={child.id}>
                  {index === 0 || orderedChildren[index - 1]?.kind !== 'content' ? (
                    <div className="delegation-card__details-label">
                      <GitBranch size={13} />
                      {t('Agent activity')}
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
                  askingRunIds={askingRunIds}
                  decisionElsewhere={decisionElsewhere}
                />
              );
            }

            const tool = toolCalls.find((candidate) => candidate.id === child.toolCallId);
            if (tool && decisionElsewhere && tool.status === 'pending_approval') {
              return <DecisionLink key={child.id} toolId={tool.id} />;
            }
            const attachmentReads = (item.children ?? [])
              .map((step) => toolCalls.find((candidate) => candidate.id === step.toolCallId))
              .filter((call): call is ToolCall => call !== undefined && readsAttachment(call));
            return tool ? (
              <ToolCallView
                key={child.id}
                tool={tool}
                displayLabel={tool && readsAttachment(tool)
                  ? numberAttachmentSteps(t('Reading the attached file'), attachmentReads.indexOf(tool) + 1, attachmentReads.length)
                  : undefined}
                onApprove={(approved, values) => onApproveTool(tool, approved, values)}
              />
            ) : null;
          })}
        </div>
      ) : null}
    </LariExpandableCard>
  );
};
