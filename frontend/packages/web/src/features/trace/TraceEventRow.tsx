import React from 'react';
import { Button, Typography } from 'antd';
import {
  BookOutlined,
  CheckCircleOutlined,
  ClockCircleOutlined,
  CloseCircleOutlined,
  DownOutlined,
  ExclamationCircleOutlined,
  FlagOutlined,
  InfoCircleOutlined,
  PlayCircleOutlined,
  StopOutlined,
} from '@ant-design/icons';
import { lariIcons } from '../../design-system/icons/lariIcons';
import { AgentRunEventType } from '../../types';
import type { TraceStep, TraceStepOutcome } from '../../types/trace';

/** How loud a row is: `danger` and `warning` get a coloured edge, `success` only colours the icon. Nothing else changes between rows. */
export type TraceRowTone = 'neutral' | 'success' | 'warning' | 'danger';

const OUTCOME_TONE: Record<TraceStepOutcome, TraceRowTone> = {
  info: 'neutral',
  progress: 'neutral',
  success: 'success',
  failure: 'danger',
  cancelled: 'neutral',
  'awaiting-approval': 'warning',
  denied: 'danger',
  'budget-alert': 'warning',
  'budget-exceeded': 'danger',
  delegation: 'neutral',
  skill: 'neutral',
  warning: 'warning',
};

/** The tone of one step. A failed hook is red even though its outcome bucket is a warning: it is the one hook line that needs a look. */
export function traceRowTone(step: TraceStep): TraceRowTone {
  if (step.type === AgentRunEventType.HookFailed) return 'danger';
  return OUTCOME_TONE[step.outcome];
}

const ToolIcon = lariIcons.tool;
const PolicyIcon = lariIcons.policy;
const TokensIcon = lariIcons.tokens;
const SearchIcon = lariIcons.search;
const ContextIcon = lariIcons.context;
const TopologyIcon = lariIcons.topology;
const AgentIcon = lariIcons.agent;
const ConversationIcon = lariIcons.conversation;

/**
 * The icon of a step: one per concept (the icon registry), and the outcome's glyph for the rest. Nothing here spins: a row of a
 * trace is something that already happened, and a spinner on "Run started" read as a run that never stops.
 */
export function traceStepIcon(step: TraceStep): React.ReactNode {
  switch (step.type) {
    case AgentRunEventType.RunCreated: return <FlagOutlined />;
    case AgentRunEventType.RunStarted: return <PlayCircleOutlined />;
    case AgentRunEventType.AgentStarted: return <AgentIcon />;
    case AgentRunEventType.ContextAssemblyStarted: return <ContextIcon />;
    case AgentRunEventType.RetrievalCompleted: return <SearchIcon />;
    case AgentRunEventType.ModelRequestStarted: return <ConversationIcon />;
    case AgentRunEventType.UsageRecorded: return <TokensIcon />;
    case AgentRunEventType.ToolCallRequested:
    case AgentRunEventType.ToolCallStarted:
    case AgentRunEventType.ToolCallProgressed:
    case AgentRunEventType.ToolCallCompleted:
      return step.outcome === 'success' || step.outcome === 'failure' ? outcomeIcon(step.outcome) : <ToolIcon />;
    case AgentRunEventType.ApprovalRequested:
    case AgentRunEventType.ToolAuthorizationDenied:
      return <PolicyIcon />;
    case AgentRunEventType.DelegationStarted:
    case AgentRunEventType.DelegationCompleted:
      return <TopologyIcon />;
    case AgentRunEventType.SkillActivated: return <BookOutlined />;
    default: return outcomeIcon(step.outcome);
  }
}

function outcomeIcon(outcome: TraceStepOutcome): React.ReactNode {
  switch (outcome) {
    case 'success': return <CheckCircleOutlined />;
    case 'failure': return <CloseCircleOutlined />;
    case 'cancelled': return <StopOutlined />;
    case 'awaiting-approval':
    case 'denied': return <PolicyIcon />;
    case 'budget-alert':
    case 'budget-exceeded':
    case 'warning': return <ExclamationCircleOutlined />;
    case 'delegation': return <TopologyIcon />;
    case 'progress': return <ClockCircleOutlined />;
    default: return <InfoCircleOutlined />;
  }
}

export interface TraceEventRowProps {
  /** The test id of the row; the three kinds of row of the timeline have their own. */
  testId: 'trace-step' | 'trace-step-group' | 'trace-tool-call-group';
  icon: React.ReactNode;
  tone?: TraceRowTone;
  /** One text: the name of the event. */
  title: string;
  /** A tag after the title (an event count). */
  badge?: React.ReactNode;
  /** The one-line summary after the title; it is cut with an ellipsis and the whole text is the tooltip. */
  summary?: string;
  /** The time of day of the event; the date is the separator above, never repeated here. */
  time: string;
  /** The full date and time and the sequence number, shown on hover. */
  timeTitle: string;
  /** How long it took, when the row knows. */
  duration?: string;
  /** Makes the row expandable: the toggle control, its accessible name and the state. */
  toggle?: { open: boolean; onToggle: () => void; label: string };
  /** Data attributes of the row (a hook's outcome, an approval decision). */
  data?: Record<string, string>;
  /** The body under the line, rendered only while the row is open. */
  children?: React.ReactNode;
}

/**
 * One event of the timeline: a single line with the icon, the title, a one-line summary, the duration and the time. The body (the
 * tool's parameters and result, the final answer) opens under the line. The row has no card of its own: a trace of fifty events is a
 * list to scan, not fifty boxes.
 */
export function TraceEventRow({
  testId,
  icon,
  tone = 'neutral',
  title,
  badge,
  summary,
  time,
  timeTitle,
  duration,
  toggle,
  data,
  children,
}: TraceEventRowProps) {
  const open = toggle?.open === true;
  // The summary is the collapsed form of the body: an open row shows the whole text in the body instead of repeating it.
  const showSummary = Boolean(summary) && !(open && children);
  return (
    <div className={`trace-event trace-event--${tone}`} data-testid={testId} {...data}>
      <div
        className={`trace-event__line${toggle ? ' trace-event__line--toggle' : ''}`}
        onClick={toggle ? () => toggle.onToggle() : undefined}
      >
        <span className="trace-event__icon" aria-hidden="true">{icon}</span>
        <Typography.Text strong className="trace-event__title">{title}</Typography.Text>
        {badge}
        {showSummary ? <span className="trace-event__summary" title={summary}>{summary}</span> : <span className="trace-event__summary" />}
        {duration ? <span className="trace-event__duration">{duration}</span> : null}
        <time className="trace-event__time" title={timeTitle}>{time}</time>
        {toggle ? (
          <Button
            type="text"
            size="small"
            className="trace-event__toggle"
            icon={<DownOutlined rotate={open ? 180 : 0} />}
            // The line toggles too: without stopping propagation the chevron toggled once and the line toggled it straight back.
            onClick={(event) => { event.stopPropagation(); toggle.onToggle(); }}
            aria-expanded={open}
            aria-label={toggle.label}
          />
        ) : <span className="trace-event__toggle-slot" aria-hidden="true" />}
      </div>
      {open && children ? <div className="trace-event__body">{children}</div> : null}
    </div>
  );
}

/** The date of the events under it: shown once for a day, never per row. */
export function TraceDateSeparator({ label }: { label: string }) {
  return <div className="trace-date-separator" role="separator" aria-label={label}><span>{label}</span></div>;
}
