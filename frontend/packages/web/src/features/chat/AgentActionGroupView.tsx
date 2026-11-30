import React, { useEffect, useState } from 'react';
import { AlertCircle, Ban, CheckCircle2, Loader2, ShieldCheck, Sparkles } from 'lucide-react';
import { ChatTimelineItem, ToolCall } from '../../types';
import { LariExpandableCard } from '../../design-system/components/LariExpandableCard';
import { LariStatusTag } from '../../design-system/components/LariStatusTag';
import { AgentActivityView } from './AgentActivityView';
import { DelegationView } from './DelegationView';
import { ThinkingView } from './ThinkingView';
import { ToolCallView } from './ToolCallView';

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
    if (item.kind === 'content' && item.content) {
      flushActions();
      entries.push({ kind: 'timeline-item', item });
    } else {
      pendingActions.push(item);
    }
  }

  flushActions();
  return entries;
}

/**
 * Render a tool-authored annotation with values from the JSON arguments. A label whose placeholder has no value (missing,
 * empty or not a scalar, as for a call that failed argument validation) is dropped, so the caller shows the tool name instead
 * of a half-filled label. `renderedByServer` is the label the runtime rendered from the same arguments; it wins when present.
 */
export function formatToolAnnotation(
  annotation: string | undefined,
  serializedArguments: string,
  renderedByServer?: string,
): string | undefined {
  const rendered = renderedByServer?.replace(/\s+/g, ' ').trim();
  if (rendered) return rendered;
  const template = annotation?.trim();
  if (!template) return undefined;

  let args: unknown;
  try {
    args = JSON.parse(serializedArguments) as unknown;
  } catch {
    args = undefined;
  }

  const getValue = (path: string): unknown => {
    return path.split('.').reduce<unknown>((current, key) => {
      if (!current || typeof current !== 'object') return undefined;
      return (current as Record<string, unknown>)[key];
    }, args);
  };

  let unresolved = false;
  const formatted = template.replace(/\$\{([\w.-]+)\}\$?|\{\{([\w.-]+)\}\}/g, (_match, dollarKey: string | undefined, braceKey: string | undefined) => {
    const value = getValue(dollarKey || braceKey || '');
    let text = '';
    if (typeof value === 'string' || typeof value === 'number' || typeof value === 'boolean') {
      text = String(value);
    } else if (Array.isArray(value)) {
      text = value.filter((entry) => ['string', 'number', 'boolean'].includes(typeof entry)).join(', ');
    }
    if (!text.trim()) unresolved = true;
    return text;
  });
  if (unresolved) return undefined;

  return formatted.replace(/\s+/g, ' ').trim() || undefined;
}

const humanizeToolName = (name: string): string => name
  .replace(/([a-z0-9])([A-Z])/g, '$1 $2')
  .replace(/[._-]+/g, ' ')
  .trim();

const getToolActionLabel = (tool: ToolCall): string =>
  formatToolAnnotation(tool.annotation, tool.arguments, tool.annotationText)
  || `Using ${humanizeToolName(tool.toolName) || 'a tool'}`;

const getTimelineActionLabel = (
  item: ChatTimelineItem,
  toolCalls: ToolCall[],
): string => {
  if (item.kind === 'tool') {
    const tool = toolCalls.find((candidate) => candidate.id === item.toolCallId);
    return tool ? getToolActionLabel(tool) : 'Using a tool';
  }
  if (item.kind === 'delegation') {
    return `Working with ${item.agentName || 'a specialist agent'}`;
  }
  if (item.kind === 'thinking') return 'Thinking through the next step';
  return item.content || 'Preparing the response';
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

export function AgentActionGroupView({
  items: unorderedItems,
  isActive,
  toolCalls,
  onApproveTool,
}: {
  items: ChatTimelineItem[];
  isActive: boolean;
  toolCalls: ToolCall[];
  onApproveTool: (tool: ToolCall, approved: boolean) => void;
}) {
  const [isOpen, setIsOpen] = useState(false);
  const items = orderGroupItems(unorderedItems);
  const orderedTools = items
    .map((item) => itemTool(item, toolCalls))
    .filter((tool): tool is ToolCall => tool !== undefined);
  const pendingApproval = orderedTools.some((tool) => tool.status === 'pending_approval');
  const failed = items.some((item) => item.status === 'failed')
    || orderedTools.some((tool) => tool.status === 'failed');
  // A run the person stopped is neither failed nor complete: it keeps a neutral tag of its own.
  const cancelled = !failed && items.some((item) => item.status === 'cancelled');
  const activeTool = [...orderedTools].reverse().find((tool) => tool.status === 'executing');
  const activeDelegation = [...items].reverse().find(
    (item) => item.kind === 'delegation' && item.status === 'running',
  );
  const latestAction = [...items].reverse().find((item) => item.kind !== 'activity') || items[items.length - 1];
  const summary = activeTool
    ? getToolActionLabel(activeTool)
    : activeDelegation
      ? getTimelineActionLabel(activeDelegation, toolCalls)
      : latestAction
        ? getTimelineActionLabel(latestAction, toolCalls)
        : 'Agent activity';
  const status = pendingApproval ? 'pending_approval' : failed ? 'failed' : cancelled ? 'cancelled' : isActive ? 'running' : 'completed';
  const statusLabels = {
    pending_approval: 'Needs approval',
    failed: 'Failed',
    cancelled: 'Cancelled',
    running: 'Working',
    completed: 'Complete',
  };

  useEffect(() => {
    if (pendingApproval) setIsOpen(true);
  }, [pendingApproval]);

  const icon = pendingApproval
    ? <ShieldCheck size={15} />
    : failed
      ? <AlertCircle size={15} />
      : cancelled
        ? <Ban size={15} />
        : status === 'running'
          ? <Loader2 size={15} className="spin" />
          : <CheckCircle2 size={15} />;

  return (
    <LariExpandableCard
      className={`action-group action-group--${status}`}
      title={summary}
      subtitle="Agent activity"
      icon={<span className="action-group__icon">{icon}</span>}
      badge={items.length > 1 ? `${items.length} steps` : undefined}
      status={<LariStatusTag status={status} labels={statusLabels} />}
      open={isOpen || pendingApproval}
      onOpenChange={setIsOpen}
    >
      <div className="action-group__details" role="region" aria-label="Agent activity details">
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
              />
            );
          }

          if (item.kind === 'delegation') {
            return (
              <DelegationView
                key={item.id}
                item={item}
                isStreaming={isActive && item.status === 'running'}
                toolCalls={toolCalls}
                onApproveTool={onApproveTool}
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

          return (
            <div className="action-group__tool" key={item.id}>
              <ToolCallView
                tool={tool}
                displayLabel={getToolActionLabel(tool)}
                compact
                onApprove={(approved) => onApproveTool(tool, approved)}
              />
            </div>
          );
        })}
      </div>
    </LariExpandableCard>
  );
}
