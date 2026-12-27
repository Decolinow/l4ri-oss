import React from 'react';
import { Button, Typography } from 'antd';
import { agentDisplayName as registeredAgentName } from '../../utils/agentName';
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
  QuestionCircleOutlined,
  StopOutlined,
} from '@ant-design/icons';
import { lariIcons } from '../../design-system/icons/lariIcons';
import { AgentRunEventType } from '../../types';
import type { TraceStep, TraceStepOutcome } from '../../types/trace';
import { formatDisplayPreciseMoney } from '../../utils/formatting';
import { getUsdToBrlRate, showsInReais } from '../../utils/reais';
import { t } from '../../i18n';
import { localizeRunStop } from '../../utils/runStopMessage';

/** The display name of an agent: the host's own default agent reads as a name in the reader's language, not as its code. */
export function agentDisplayName(name: string): string {
  // The host's own agents read by their registered labels, as everywhere else.
  return name === 'DefaultAgent' ? t('Default assistant') : registeredAgentName(name);
}

/** One part of a usage line of the runtime (`Input: 4`, `Est. Cost: 0.002 USD`); a part this does not know is kept as written. */
function localizeUsagePart(part: string, usdToBrl: number | null): string {
  const cost = /^Est\. Cost: (\d+(?:\.\d+)?) ([A-Z]{3})$/.exec(part);
  if (cost) {
    const amount = Number(cost[1]);
    const value = showsInReais(cost[2], usdToBrl) ? formatDisplayPreciseMoney(amount * usdToBrl, 'BRL') : formatDisplayPreciseMoney(amount, cost[2]);
    return t('Estimated cost: {cost}', { cost: value });
  }
  const field = /^(Input|Output|Cache read|Cache write|Cache hit|Thinking|Reserve model|Model|Vision): (.+)$/.exec(part);
  if (field) {
    const [, name, value] = field;
    switch (name) {
      case 'Input': return t('Input: {count}', { count: value });
      case 'Output': return t('Output: {count}', { count: value });
      case 'Cache read': return t('Cache read: {count}', { count: value });
      case 'Cache write': return t('Cache write: {count}', { count: value });
      case 'Cache hit': return t('Cache hit: {value}', { value });
      case 'Thinking': return t('Thinking: {count}', { count: value });
      case 'Reserve model': return t('Reserve model: {model}', { model: value });
      case 'Vision': return t('Vision: {model}', { model: value });
      default: return t('Model: {model}', { model: value });
    }
  }
  if (part === 'Cost: unpriced') return t('Cost: unpriced');
  if (part === 'Usage not reported') return t('Usage not reported');
  if (part === 'No price known') return t('No price known');
  if (part === 'Outcome review call') return t('Outcome review call');
  return part;
}

/** A line the runtime writes about the run itself (started, delegated, stopped), in the reader's language. */
function localizeRunMessage(detail: string): string | undefined {
  const started = /^Run started for agent '(.+)'\.$/.exec(detail);
  if (started) return t('Run started for agent {name}.', { name: agentDisplayName(started[1]) });
  const completed = /^Run completed for (?:agent )?'(.+)'( without tool execution)?\.$/.exec(detail);
  if (completed) return t('Run completed for agent {name}.', { name: agentDisplayName(completed[1]) });
  const delegating = /^Delegating to agent '(.+)'\.$/.exec(detail);
  if (delegating) return t('Delegating to agent {name}.', { name: agentDisplayName(delegating[1]) });
  const delegated = /^Delegation to agent '(.+)' (completed|failed)\.$/.exec(detail);
  if (delegated) {
    const [, name, outcome] = delegated;
    // Older runs wrote the agent's id here; an id says nothing to a person.
    if (/^[0-9a-f]{8}-[0-9a-f]{4}-/i.test(name)) return outcome === 'failed' ? t('The delegation failed.') : t('The delegation completed.');
    return outcome === 'failed'
      ? t('Delegation to agent {name} failed.', { name: agentDisplayName(name) })
      : t('Delegation to agent {name} completed.', { name: agentDisplayName(name) });
  }
  const waiting = /^Delegation to agent '(.+)' is waiting for (approval|the user's answer)\.$/.exec(detail);
  if (waiting) {
    const [, name, what] = waiting;
    const answer = what !== 'approval';
    // The runtime writes the agent's id here; an id says nothing to a person.
    if (/^[0-9a-f]{8}-[0-9a-f]{4}-/i.test(name)) return answer ? t('The delegation is waiting for an answer.') : t('The delegation is waiting for approval.');
    return answer
      ? t('Delegation to agent {name} is waiting for an answer.', { name: agentDisplayName(name) })
      : t('Delegation to agent {name} is waiting for approval.', { name: agentDisplayName(name) });
  }
  const stop = localizeRunStop(detail);
  if (stop) return stop;
  if (detail === 'Checking the answer before showing it.') return t('Checking the answer before showing it.');
  if (detail === 'Resuming run after approval.') return t('Resuming the run after the approval.');
  if (detail === 'Resuming run after the user\'s response.') return t('Resuming the run after the answer.');
  if (detail === 'Resuming run after delegated child finished.') return t('Resuming the run after the delegated agent finished.');
  const skill = /^Skill '(.+)' activated\.$/.exec(detail);
  if (skill) return t('Skill activated: {skill}', { skill: skill[1] });
  return undefined;
}

/** The line of a step in the reader's language. The runtime writes its usage, iteration and run lines in English. */
export function localizeTraceDetail(step: Pick<TraceStep, 'type' | 'detail'>, usdToBrl: number | null = getUsdToBrlRate()): string | undefined {
  const detail = step.detail;
  if (!detail) return detail;
  const iteration = /^Reiterating with tool results \(Iteration (\d+)\)\.?$/.exec(detail);
  if (iteration) return t('Continuing with the tool results (step {step}).', { step: iteration[1] });
  const run = localizeRunMessage(detail);
  if (run) return run;
  if (step.type !== AgentRunEventType.UsageRecorded && step.type !== AgentRunEventType.GenerationRecorded) return detail;
  return detail.split(' | ').map((part) => localizeUsagePart(part, usdToBrl)).join(' | ');
}

/** How loud a row is: `danger` and `warning` get a coloured edge, `success` only colours the icon. Nothing else changes between rows. */
export type TraceRowTone = 'neutral' | 'success' | 'warning' | 'danger';

const OUTCOME_TONE: Record<TraceStepOutcome, TraceRowTone> = {
  info: 'neutral',
  progress: 'neutral',
  success: 'success',
  failure: 'danger',
  cancelled: 'neutral',
  'awaiting-approval': 'warning',
  'awaiting-input': 'warning',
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
    case AgentRunEventType.RunCreated: return <FlagOutlined aria-hidden />;
    case AgentRunEventType.RunStarted: return <PlayCircleOutlined aria-hidden />;
    case AgentRunEventType.AgentStarted: return <AgentIcon aria-hidden />;
    case AgentRunEventType.ContextAssemblyStarted: return <ContextIcon aria-hidden />;
    case AgentRunEventType.RetrievalCompleted: return <SearchIcon aria-hidden />;
    case AgentRunEventType.ModelRequestStarted: return <ConversationIcon aria-hidden />;
    case AgentRunEventType.UsageRecorded:
    case AgentRunEventType.GenerationRecorded: return <TokensIcon aria-hidden />;
    case AgentRunEventType.ToolCallRequested:
    case AgentRunEventType.ToolCallStarted:
    case AgentRunEventType.ToolCallProgressed:
    case AgentRunEventType.ToolCallCompleted:
      return step.outcome === 'success' || step.outcome === 'failure' ? outcomeIcon(step.outcome) : <ToolIcon aria-hidden />;
    case AgentRunEventType.ApprovalRequested:
    case AgentRunEventType.ToolAuthorizationDenied:
      return <PolicyIcon aria-hidden />;
    case AgentRunEventType.DelegationStarted:
    case AgentRunEventType.DelegationCompleted:
      return <TopologyIcon aria-hidden />;
    case AgentRunEventType.SkillActivated: return <BookOutlined aria-hidden />;
    default: return outcomeIcon(step.outcome);
  }
}

function outcomeIcon(outcome: TraceStepOutcome): React.ReactNode {
  switch (outcome) {
    case 'success': return <CheckCircleOutlined aria-hidden />;
    case 'failure': return <CloseCircleOutlined aria-hidden />;
    case 'cancelled': return <StopOutlined aria-hidden />;
    case 'awaiting-input': return <QuestionCircleOutlined aria-hidden />;
    case 'awaiting-approval':
    case 'denied': return <PolicyIcon aria-hidden />;
    case 'budget-alert':
    case 'budget-exceeded':
    case 'warning': return <ExclamationCircleOutlined aria-hidden />;
    case 'delegation': return <TopologyIcon aria-hidden />;
    case 'progress': return <ClockCircleOutlined aria-hidden />;
    default: return <InfoCircleOutlined aria-hidden />;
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
            icon={<DownOutlined aria-hidden rotate={open ? 180 : 0} />}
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
