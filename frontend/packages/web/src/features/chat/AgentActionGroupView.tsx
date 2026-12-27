import type { ApprovalValues } from '../../types/chat';
import React, { useEffect, useState } from 'react';
import { AlertCircle, Ban, CheckCircle2, Loader2, MessageCircleQuestion, ShieldCheck, Sparkles } from 'lucide-react';
import { ChatTimelineItem, ToolCall } from '../../types';
import { LariExpandableCard } from '../../design-system/components/LariExpandableCard';
import { LariStatusTag } from '../../design-system/components/LariStatusTag';
import { AgentActivityView } from './AgentActivityView';
import { DelegationView } from './DelegationView';
import { findDelegationWait, RUN_WAIT_LABELS, type RunWait } from './runWaiting';
import { ThinkingView } from './ThinkingView';
import { ToolCallView } from './ToolCallView';
import { toolLabel } from '../../utils/toolName';
import { agentDisplayName } from '../../utils/agentName';
import { t, tn, msg } from '../../i18n';
import { formatToolAnnotation, numberAttachmentSteps } from './toolAnnotation';
import { DecisionLink } from './pendingDecisions';

export { formatToolAnnotation };

export type ChatDisplayEntry =
  | { kind: 'timeline-item'; item: ChatTimelineItem }
  | { kind: 'action-group'; id: string; items: ChatTimelineItem[] };

/** Keep each run of internal activity together and close it at the next visible agent response. */
export function groupTimelineActions(items: ChatTimelineItem[]): ChatDisplayEntry[] {
  const entries: ChatDisplayEntry[] = [];
  let pendingActions: ChatTimelineItem[] = [];

  const flushActions = () => {
    if (!pendingActions.length) return;
    entries.push({
      kind: 'action-group',
      id: `action-group-${pendingActions[0].id}`,
      items: pendingActions,
    });
    pendingActions = [];
  };

  for (const item of items) {
    if (item.kind === 'job' || item.kind === 'question' || item.kind === 'notice') {
      // A background job, a question for the person or a notice must stay visible, not folded into a collapsed group.
      flushActions();
      entries.push({ kind: 'timeline-item', item });
    } else if ((item.kind === 'content' && item.content) || item.kind === 'media') {
      flushActions();
      entries.push({ kind: 'timeline-item', item });
    } else {
      pendingActions.push(item);
    }
  }

  flushActions();
  return entries;
}

// The reducer keeps 'Delegated agent' as the name of a specialist the server did not name.
const specialistName = (name?: string): string => (name === msg('Delegated agent') ? t(name) : agentDisplayName(name) || t('a specialist agent'));

const humanizeToolName = (name: string): string => toolLabel(name)
  .replace(/([a-z0-9])([A-Z])/g, '$1 $2')
  .replace(/[._-]+/g, ' ')
  .trim();

// The built-in file and memory tools in a sentence, while they run and once they are over: their names are not words for a person.
const FILE_TOOL_LABELS: Readonly<Record<string, readonly [running: string, over: string]>> = {
  read_file: [msg('Reading a file'), msg('Read a file')],
  write_file: [msg('Writing a file'), msg('Wrote a file')],
  edit_file: [msg('Editing a file'), msg('Edited a file')],
  delete_file: [msg('Deleting a file'), msg('Deleted a file')],
  move_file: [msg('Moving a file'), msg('Moved a file')],
  find_in_file: [msg('Searching a file'), msg('Searched a file')],
  grep_search: [msg('Searching the files'), msg('Searched the files')],
  read_skill: [msg('Consulting instructions'), msg('Consulted instructions')],
  search_memory: [msg('Searching memories'), msg('Searched memories')],
  save_memory: [msg('Saving a memory'), msg('Saved a memory')],
  update_memory: [msg('Updating a memory'), msg('Updated a memory')],
  delete_memory: [msg('Forgetting a memory'), msg('Forgot a memory')],
  'home.list_entities': [msg('Checking the home'), msg('Checked the home')],
  'home.get_state': [msg('Checking the home'), msg('Checked the home')],
};

const getToolActionLabel = (tool: ToolCall): string => {
  // The annotation of this tool names a skill by its key, which says nothing to a person.
  if (tool.toolName === 'read_skill') return t('Consulting instructions');
  const annotated = formatToolAnnotation(tool.annotation, tool.arguments, tool.annotationText);
  if (annotated) return annotated;
  const file = FILE_TOOL_LABELS[tool.toolName];
  return file ? t(file[0]) : t('Using {tool}', { tool: humanizeToolName(tool.toolName) || t('a tool') });
};

const getTimelineActionLabel = (
  item: ChatTimelineItem,
  toolCalls: ToolCall[],
): string => {
  if (item.kind === 'tool') {
    const tool = toolCalls.find((candidate) => candidate.id === item.toolCallId);
    return tool ? getToolActionLabel(tool) : t('Using a tool');
  }
  if (item.kind === 'delegation') {
    return t('Working with {agent}', { agent: specialistName(item.agentName) });
  }
  if (item.kind === 'thinking') return t('Thinking through the next step');
  return item.content || t('Preparing the response');
};

/**
 * The header of steps that are over. A tool words its label as what it is doing ("Searching memories"), which would read as
 * work still going on, so such a label gives way to the tool's name.
 */
const getFinishedActionLabel = (item: ChatTimelineItem, toolCalls: ToolCall[]): string => {
  if (item.kind === 'delegation') return t('Worked with {agent}', { agent: specialistName(item.agentName) });
  if (item.kind === 'thinking') return t('Thought through the next step');
  // A lifecycle card says what last happened to the run, in the server's own words.
  if (item.kind === 'activity') return getTimelineActionLabel(item, toolCalls);
  const label = getTimelineActionLabel(item, toolCalls);
  if (!/^\w+(ing|ando|endo|indo)\b/.test(label)) return label;
  const tool = item.kind === 'tool' ? toolCalls.find((candidate) => candidate.id === item.toolCallId) : undefined;
  if (!tool) return t('Agent activity');
  const file = FILE_TOOL_LABELS[tool.toolName];
  return file ? t(file[1]) : t('Used {tool}', { tool: humanizeToolName(tool.toolName) || t('a tool') });
};

const itemTool = (item: ChatTimelineItem, toolCalls: ToolCall[]) => item.kind === 'tool'
  ? toolCalls.find((candidate) => candidate.id === item.toolCallId)
  : undefined;

/**
 * The lifecycle card ("Agent finished", "Agent stopped") is anchored at the first run event so the status card never jumps
 * below the answer. Inside a group of steps it reads as the conclusion, so a finished one is listed last; the order of every
 * other step is kept.
 */
export function orderGroupItems(items: ChatTimelineItem[]): ChatTimelineItem[] {
  const isConclusion = (item: ChatTimelineItem) => item.kind === 'activity' && item.status !== 'running';
  return [...items.filter((item) => !isConclusion(item)), ...items.filter(isConclusion)];
}

/** A finished call that only said "still working, ask again": the next call of the same tool continues it. */
const saysStillWorking = (tool: ToolCall): boolean => tool.status === 'completed' && /"portraitPending"\s*:\s*true/.test(tool.result ?? '');

/** Repeated polling calls read as one step: a "still working" call gives way to the later call of the same tool. */
export function withoutSupersededPolls(items: ChatTimelineItem[], toolCalls: ToolCall[]): ChatTimelineItem[] {
  return items.filter((item, index) => {
    const tool = itemTool(item, toolCalls);
    return !tool || !saysStillWorking(tool)
      || !items.slice(index + 1).some((later) => itemTool(later, toolCalls)?.toolName === tool.toolName);
  });
}

export function AgentActionGroupView({
  items: unorderedItems,
  isActive,
  toolCalls,
  onApproveTool,
  isLive = false,
  answering = false,
  awaitingAnswer = false,
  askingRunIds,
  runWait,
  decisionElsewhere = false,
}: {
  items: ChatTimelineItem[];
  isActive: boolean;
  toolCalls: ToolCall[];
  onApproveTool: (tool: ToolCall, approved: boolean, values?: ApprovalValues) => void;
  /** The run of this message is being followed, whether or not this group is its latest one. */
  isLive?: boolean;
  /** The run is streaming the answer that follows these steps, so they are not yet over. */
  answering?: boolean;
  /** An open question belongs to the steps of this group. */
  awaitingAnswer?: boolean;
  askingRunIds?: ReadonlySet<string>;
  /** What the run of this message is stopped on, shown by its lifecycle card. */
  runWait?: RunWait;
  /** The message draws the pending decisions itself, so this group does not open by itself for them. */
  decisionElsewhere?: boolean;
}) {
  const [isOpen, setIsOpen] = useState(false);
  const items = orderGroupItems(withoutSupersededPolls(unorderedItems, toolCalls));
  const orderedTools = items
    .map((item) => itemTool(item, toolCalls))
    .filter((tool): tool is ToolCall => tool !== undefined);
  // A specialist's own tool calls are nested in its delegation card, not listed as steps of the group.
  const pendingApproval = orderedTools.some((tool) => tool.status === 'pending_approval')
    || items.some((item) => item.kind === 'delegation'
      && findDelegationWait(item, toolCalls, new Set()) === 'pending_approval');
  const failed = items.some((item) => item.status === 'failed')
    || orderedTools.some((tool) => tool.status === 'failed');
  const rejected = !failed && (items.some((item) => item.status === 'rejected')
    || orderedTools.some((tool) => tool.status === 'rejected'));
  // A run the person stopped is neither failed nor complete: it keeps a neutral tag of its own.
  const cancelled = !failed && items.some((item) => item.status === 'cancelled');
  const activeTool = [...orderedTools].reverse().find((tool) => tool.status === 'executing');
  const activeDelegation = [...items].reverse().find(
    (item) => item.kind === 'delegation' && item.status === 'running',
  );
  const latestAction = [...items].reverse().find((item) => item.kind !== 'activity') || items[items.length - 1];
  // A specialist can go on working in an earlier group, for example after its question was answered.
  const working = isActive || answering || (isLive && activeDelegation !== undefined);
  const status = pendingApproval
    ? 'pending_approval'
    : awaitingAnswer
      ? 'awaiting_input'
      : failed ? 'failed' : cancelled ? 'cancelled' : working ? 'running' : rejected ? 'rejected' : 'completed';
  const over = status !== 'running' && status !== 'pending_approval' && status !== 'awaiting_input';
  const summary = activeTool
    ? getToolActionLabel(activeTool)
    : activeDelegation
      ? getTimelineActionLabel(activeDelegation, toolCalls)
      : latestAction
        ? (over ? getFinishedActionLabel : getTimelineActionLabel)(latestAction, toolCalls)
        : t('Agent activity');
  const statusLabels = {
    ...Object.fromEntries(Object.entries(RUN_WAIT_LABELS).map(([key, value]) => [key, t(value)])),
    failed: t('Failed'),
    cancelled: t('Cancelled'),
    rejected: t('Rejected'),
    running: t('Working'),
    completed: t('Complete'),
  };

  const attachmentReads = orderedTools.filter((tool) => getToolActionLabel(tool) === t('Reading the attached file'));

  useEffect(() => {
    if (pendingApproval && !decisionElsewhere) setIsOpen(true);
  }, [pendingApproval, decisionElsewhere]);

  const icon = pendingApproval
    ? <ShieldCheck size={15} />
    : status === 'awaiting_input'
      ? <MessageCircleQuestion size={15} />
    : failed
      ? <AlertCircle size={15} />
      : cancelled || status === 'rejected'
        ? <Ban size={15} />
        : status === 'running'
          ? <Loader2 size={15} className="spin" />
          : <CheckCircle2 size={15} />;

  return (
    <LariExpandableCard
      className={`action-group action-group--${status}`}
      title={summary}
      subtitle={t('Agent activity')}
      icon={<span className="action-group__icon">{icon}</span>}
      badge={items.length > 1 ? tn(items.length, '{count} step', '{count} steps') : undefined}
      status={<LariStatusTag status={status} labels={statusLabels} />}
      open={isOpen || (pendingApproval && !decisionElsewhere)}
      onOpenChange={setIsOpen}
    >
      <div className="action-group__details" role="region" aria-label={t('Agent activity details')}>
        {items.map((item, index) => {
          if (item.kind === 'thinking') {
            return (
              <ThinkingView
                key={item.id}
                item={item}
                isStreaming={isActive && index === items.length - 1}
                defaultOpen={false}
                collapseOnComplete={false}
              />
            );
          }

          if (item.kind === 'activity') {
            return (
              <AgentActivityView
                key={item.id}
                item={item}
                isStreaming={isActive && item.status === 'running'}
                runWait={runWait}
              />
            );
          }

          if (item.kind === 'delegation') {
            return (
              <DelegationView
                key={item.id}
                item={item}
                isStreaming={(isActive || isLive) && item.status === 'running'}
                toolCalls={toolCalls}
                onApproveTool={onApproveTool}
                askingRunIds={askingRunIds}
                decisionElsewhere={decisionElsewhere}
              />
            );
          }

          const tool = itemTool(item, toolCalls);
          if (!tool) {
            return (
              <div className="action-group__fallback" key={item.id}>
                <Sparkles size={14} />
                <span>{getTimelineActionLabel(item, toolCalls)}</span>
              </div>
            );
          }

          if (decisionElsewhere && tool.status === 'pending_approval') {
            return <DecisionLink key={item.id} toolId={tool.id} />;
          }

          return (
            <div className="action-group__tool" key={item.id}>
              <ToolCallView
                tool={tool}
                displayLabel={numberAttachmentSteps(getToolActionLabel(tool), attachmentReads.indexOf(tool) + 1, attachmentReads.length)}
                compact
                onApprove={(approved, values) => onApproveTool(tool, approved, values)}
              />
            </div>
          );
        })}
      </div>
    </LariExpandableCard>
  );
}
