import React, { useState } from 'react';
import { useAuth } from '../../app/AuthContext';
import { useNavigationTrail } from '../../app/frontend/useNavigationTrail';
import { useRunTrace } from '../../hooks/useRunTrace';
import { LariEmptyState as EmptyState } from '../../design-system/components';
import { ToolCallView } from '../chat/ToolCallView';
import { RunTrace, TraceStep, TraceStepOutcome } from '../../types/trace';
import { lariIcons } from '../../design-system/icons/lariIcons';
import { AgentRunEventType, ToolCall } from '../../types';
import {
  approvalDecisionOf,
  assembleOutputText,
  buildTraceTree,
  eventDataToShow,
  FinalResponse,
  finalResponseOf,
  friendlyToolName,
  groupTraceSteps,
  opaqueToolIdOf,
  streamTextOf,
  summarizeTrace,
  TraceTreeNode,
} from './traceProjection';
import { MarkdownContent } from '../chat/MarkdownContent';
import { Alert, Button, Card, Flex, Space, Tag, Typography } from 'antd';
import { LariLoader } from '../../design-system/components/LariLoader';
import { LariStatusTag } from '../../design-system/components/LariStatusTag';
import { LariCopyChip } from '../../design-system/components/LariCopyChip';
import { LariCodeBlock } from '../../design-system/components/LariCodeBlock';
import type { LariStatusTone } from '../../utils/labels';
import { LariPageHeader } from '../../design-system/layouts';
import { BranchesOutlined, CopyOutlined, DownOutlined, ReloadOutlined } from '@ant-design/icons';
import { TraceDateSeparator, TraceEventRow, traceRowTone, traceStepIcon } from './TraceEventRow';
import { formatRunDuration } from './runHistoryQuery';
import { useFormatters } from '../../hooks/useFormatters';
import { API_URL } from '../../services/http/api';

const TopologyIcon = lariIcons.topology;

/** The time of an event inside the line (the date is the separator above), and its full date and sequence for the tooltip. */
function useEventTime() {
  const { formatDate } = useFormatters();
  return (step: TraceStep) => ({
    time: formatDate(step.timestamp, 'time'),
    timeTitle: `${formatDate(step.timestamp)} · #${step.sequence}`,
  });
}

/** The day of an event, as the separator prints it. */
function useDayLabel() {
  const { formatDate } = useFormatters();
  return (step: TraceStep) => formatDate(step.timestamp, 'date');
}

const toolStatusForOutcome = (step: TraceStep): ToolCall['status'] => {
  switch (step.type) {
    case AgentRunEventType.ToolCallCompleted:
      return step.event.data?.isError ? 'failed' : 'completed';
    case AgentRunEventType.ApprovalRequested:
      return 'pending_approval';
    case AgentRunEventType.ToolAuthorizationDenied:
      return 'failed';
    default:
      return 'executing';
  }
};

/** Renders a tool call with its inputs, outcome, and any pending approval action. */
function TraceToolStep({
  steps,
  onDecideApproval,
}: {
  steps: TraceStep[];
  onDecideApproval?: (runId: string, toolCallId: string, approved: boolean) => Promise<void>;
}) {
  const started = steps.find((step) => step.type === AgentRunEventType.ToolCallStarted);
  const terminal = [...steps].reverse().find((step) => [
    AgentRunEventType.ToolCallCompleted,
    AgentRunEventType.ToolAuthorizationDenied,
    AgentRunEventType.ApprovalRequested,
  ].includes(step.type)) ?? steps[steps.length - 1];
  const startData = started?.event.data ?? {};
  const finalData = terminal.event.data ?? {};
  const data = { ...startData, ...finalData };
  const args = startData.arguments ?? finalData.arguments;
  const isDenied = terminal.type === AgentRunEventType.ToolAuthorizationDenied;
  const isCompleted = terminal.type === AgentRunEventType.ToolCallCompleted;
  const runId = terminal.event.sourceRunId || terminal.event.runId || started?.event.sourceRunId || started?.event.runId;
  const toolCallId = started?.toolCallId || terminal.toolCallId || finalData.toolCallId;
  const tool: ToolCall = {
    id: toolCallId || terminal.id,
    ...(toolCallId ? { toolCallId } : {}),
    ...(runId ? { runId } : {}),
    toolName: friendlyToolName(String(startData.toolName || finalData.toolName || 'Tool')),
    arguments: args === undefined || args === null
      ? 'Input was not recorded for this event.'
      : typeof args === 'string' ? args : JSON.stringify(args, null, 2),
    sequence: steps[0].sequence,
    status: toolStatusForOutcome(terminal),
    result:
      isCompleted
        ? (typeof data.result === 'string' ? data.result : JSON.stringify(data.result ?? '', null, 2))
        : isDenied
          ? (data.reason || data.error || terminal.detail)
          : undefined,
  };
  return <ToolCallView
    tool={tool}
    defaultOpen
    onApprove={onDecideApproval && runId && toolCallId
      ? (approved) => onDecideApproval(runId, toolCallId, approved)
      : undefined}
  />;
}

/** The full id of a tool the runtime knew only by its id: the title carries the short name, the chip the value. */
function ToolIdChip({ step }: { step: TraceStep }) {
  const id = opaqueToolIdOf(step.event);
  return id ? <LariCopyChip value={id} label="tool id" className="trace-event__chip" /> : null;
}

function TraceToolCallGroupRow({
  steps,
  onDecideApproval,
}: {
  steps: TraceStep[];
  onDecideApproval?: (runId: string, toolCallId: string, approved: boolean) => Promise<void>;
}) {
  const timeOf = useEventTime();
  const [isOpen, setIsOpen] = useState(false);
  const first = steps[0];
  const last = steps[steps.length - 1];
  const elapsed = Date.parse(last.timestamp) - Date.parse(first.timestamp);
  return (
    <TraceEventRow
      testId="trace-tool-call-group"
      icon={traceStepIcon(last)}
      tone={traceRowTone(last)}
      title={last.title}
      badge={<Tag>{steps.length} events</Tag>}
      duration={Number.isFinite(elapsed) && steps.length > 1 ? formatRunDuration(elapsed) : undefined}
      {...timeOf(first)}
      toggle={{ open: isOpen, onToggle: () => setIsOpen((open) => !open), label: `${isOpen ? 'Collapse' : 'Expand'} ${last.title}` }}
    >
      <Flex vertical gap="small">
        <ToolIdChip step={first} />
        <TraceToolStep steps={steps} onDecideApproval={onDecideApproval} />
      </Flex>
    </TraceEventRow>
  );
}

/** Renders a `SkillActivated` step: which skill was read and which tools it just granted for the rest of the run. */
function TraceSkillActivatedStep({ step }: { step: TraceStep }) {
  const data = step.event.data ?? {};
  const grantedToolNames: string[] = Array.isArray(data.grantedToolNames) ? data.grantedToolNames : [];
  return (
    <Flex vertical gap="small">
      <Typography.Paragraph>
        Skill <code>{data.skillKey ?? 'unknown'}</code> was read; its tools are now available for the
        rest of this run.
      </Typography.Paragraph>
      {grantedToolNames.length > 0 && (
        <ul aria-label="Granted tools" className="lari-u-margin-0 lari-u-padding-left-20px">
          {grantedToolNames.map((name) => <li key={name}><code>{name}</code></li>)}
        </ul>
      )}
    </Flex>
  );
}

interface ArtifactFile {
  fileId: string;
  name: string;
  bytes?: number;
}

/**
 * Renders an `ArtifactProduced` step of a CLI run: the files it kept, each with a download button, and the files it did not
 * keep with the reason. The download is an authenticated request (the route applies the run's access rule), saved from a blob.
 * Other artifact events (a generated asset, for example) have no `files` list and keep the plain event data.
 */
function TraceArtifactFiles({ step }: { step: TraceStep }) {
  const { accessToken } = useAuth();
  const [failedId, setFailedId] = useState<string | null>(null);
  const data = step.event.data ?? {};
  const files: ArtifactFile[] = Array.isArray(data.files)
    ? data.files.filter((file: any) => file && typeof file.fileId === 'string' && typeof file.name === 'string')
    : [];
  const skipped: { name: string; reason: string }[] = Array.isArray(data.skipped)
    ? data.skipped.filter((file: any) => file && typeof file.name === 'string')
    : [];

  const download = async (file: ArtifactFile) => {
    setFailedId(null);
    try {
      const response = await fetch(
        `${API_URL}/api/lari/runs/${encodeURIComponent(step.event.sourceRunId ?? step.event.runId)}/artifacts/${encodeURIComponent(file.fileId)}`,
        { headers: { Authorization: `Bearer ${accessToken}` } },
      );
      if (!response.ok) throw new Error(String(response.status));
      const url = URL.createObjectURL(await response.blob());
      const anchor = document.createElement('a');
      anchor.href = url;
      anchor.download = file.name.split('/').pop() || 'artifact.txt';
      anchor.click();
      URL.revokeObjectURL(url);
    } catch {
      setFailedId(file.fileId);
    }
  };

  return (
    <Flex vertical gap="small">
      {files.length > 0 && (
        <ul aria-label="Produced files" className="lari-u-margin-0 lari-u-padding-left-20px">
          {files.map((file) => (
            <li key={file.fileId}>
              <Button type="link" onClick={() => void download(file)} aria-label={`Download ${file.name}`}>{file.name}</Button>
              {typeof file.bytes === 'number' && <Typography.Text type="secondary"> {file.bytes} bytes</Typography.Text>}
              {failedId === file.fileId && <Typography.Text type="danger" role="alert"> The download failed or the file has expired.</Typography.Text>}
            </li>
          ))}
        </ul>
      )}
      {skipped.length > 0 && (
        <ul aria-label="Files not kept" className="lari-u-margin-0 lari-u-padding-left-20px">
          {skipped.map((file) => <li key={file.name}><code>{file.name}</code>: {file.reason}</li>)}
        </ul>
      )}
    </Flex>
  );
}

const HOOK_TAG_TONE: Partial<Record<TraceStepOutcome, LariStatusTone>> = {
  success: 'success',
  warning: 'warning',
  info: 'info',
  failure: 'error',
  'awaiting-approval': 'warning',
  'budget-alert': 'warning',
  denied: 'error',
};

const isHookStep = (step: TraceStep) => step.type === AgentRunEventType.HookStarted
  || step.type === AgentRunEventType.HookCompleted
  || step.type === AgentRunEventType.HookFailed;

/**
 * A hook run is secondary information next to tool calls and model output, so it is one compact line like every event: the outcome
 * icon, the hook's name, a tag with the outcome (12px, as on every row), what it ran and how long it took. A failed hook is the one
 * that needs a look: red, with an edge on the left.
 */
function TraceHookRow({ step }: { step: TraceStep }) {
  const timeOf = useEventTime();
  const outcomeLabel = step.type === AgentRunEventType.HookCompleted
    ? 'completed'
    : step.type === AgentRunEventType.HookFailed ? 'failed' : 'started';
  return (
    <TraceEventRow
      testId="trace-step"
      data={{ 'data-hook-outcome': outcomeLabel }}
      icon={traceStepIcon(step)}
      tone={traceRowTone(step)}
      title={step.title}
      badge={<LariStatusTag status={outcomeLabel} tone={HOOK_TAG_TONE[step.outcome] ?? 'neutral'} />}
      summary={step.detail}
      {...timeOf(step)}
    />
  );
}

/**
 * The decision on a tool approval is one compact line, like a hook: the outcome icon, the title ("Approval granted" or "Approval
 * rejected"), a tag with the decision, who decided and the reason when the event carries them, and when it happened.
 */
function TraceApprovalDecidedRow({ step }: { step: TraceStep }) {
  const timeOf = useEventTime();
  const decision = approvalDecisionOf(step.event);
  return (
    <TraceEventRow
      testId="trace-step"
      data={{ 'data-approval-decision': String(decision) }}
      icon={traceStepIcon(step)}
      tone={traceRowTone(step)}
      title={step.title}
      badge={<LariStatusTag status={decision} tone={decision === 'approved' ? 'success' : decision === 'rejected' ? 'error' : 'neutral'} />}
      summary={step.detail}
      {...timeOf(step)}
    />
  );
}

/**
 * The final response of a completed run, rendered as the chat renders an answer (markdown), with a copy control. The runtime clips
 * the text on the event, so a clipped response says so; a run completed before the event carried the response shows the text
 * assembled from its output events and says that too.
 */
function TraceFinalResponse({ response }: { response: FinalResponse }) {
  const [copied, setCopied] = useState(false);
  const copy = async () => {
    try {
      await navigator.clipboard.writeText(response.text);
      setCopied(true);
      window.setTimeout(() => setCopied(false), 1500);
    } catch { /* clipboard is optional in embedded browsers */ }
  };
  return (
    <div data-testid="trace-final-response">
      <Flex justify="space-between" align="center" gap="small">
        <Typography.Text strong>Final response</Typography.Text>
        <Button
          type="text"
          size="small"
          icon={<CopyOutlined />}
          aria-label="Copy final response"
          onClick={(event) => { event.stopPropagation(); void copy(); }}
        >
          {copied ? 'Copied!' : 'Copy'}
        </Button>
      </Flex>
      <div data-testid="trace-final-response-text" className="lari-u-overflow-wrap-anywhere lari-u-overflow-auto lari-u-max-height-320px">
        <MarkdownContent markdown={response.text} />
      </div>
      {response.truncated && (
        <Typography.Text type="secondary" data-testid="trace-final-response-clipped">
          Clipped: showing the first {response.text.length.toLocaleString('en-US')} of {response.characters.toLocaleString('en-US')} characters. The chat keeps the whole answer.
        </Typography.Text>
      )}
      {response.assembled && (
        <Typography.Text type="secondary" data-testid="trace-final-response-assembled">
          Assembled from the output events of this run.
        </Typography.Text>
      )}
    </div>
  );
}

function TraceStepRow({
  step,
  assembledOutput,
  onDecideApproval,
}: {
  step: TraceStep;
  /** The text of this run's own output events: the final response of a run that completed before the event carried it. */
  assembledOutput?: string;
  onDecideApproval?: (runId: string, toolCallId: string, approved: boolean) => Promise<void>;
}) {
  const timeOf = useEventTime();
  const finalResponse = finalResponseOf(step, assembledOutput);
  // A completed run opens on its answer: it is what the trace is read for.
  const [isOpen, setIsOpen] = useState(finalResponse !== undefined);
  if (isHookStep(step)) return <TraceHookRow step={step} />;
  if (step.type === AgentRunEventType.ApprovalDecided) return <TraceApprovalDecidedRow step={step} />;
  const eventData = eventDataToShow(step);
  const hasDetail = Boolean(step.detail) || eventData !== undefined || finalResponse !== undefined;
  const isToolStep = [
    AgentRunEventType.ToolCallRequested,
    AgentRunEventType.ToolCallStarted,
    AgentRunEventType.ToolCallProgressed,
    AgentRunEventType.ToolCallCompleted,
    AgentRunEventType.ApprovalRequested,
    AgentRunEventType.ToolAuthorizationDenied,
  ].includes(step.type);
  const isSkillActivationStep = step.type === AgentRunEventType.SkillActivated;
  const isCliArtifactStep = step.type === AgentRunEventType.ArtifactProduced && Array.isArray(step.event.data?.files);
  const expandable = hasDetail || isToolStep;

  return (
    <TraceEventRow
      testId="trace-step"
      icon={traceStepIcon(step)}
      tone={traceRowTone(step)}
      title={step.title}
      summary={isToolStep ? undefined : step.detail}
      {...timeOf(step)}
      toggle={expandable ? { open: isOpen, onToggle: () => setIsOpen((open) => !open), label: `${isOpen ? 'Collapse' : 'Expand'} ${step.title}` } : undefined}
    >
      <Flex vertical gap="small">
        {isToolStep
          ? <div><ToolIdChip step={step} /><TraceToolStep steps={[step]} onDecideApproval={onDecideApproval} /></div>
          : isSkillActivationStep
            ? <TraceSkillActivatedStep step={step} />
            : isCliArtifactStep
              ? <TraceArtifactFiles step={step} />
              : <>
                {step.detail && <Typography.Paragraph>{step.detail}</Typography.Paragraph>}
                {finalResponse && <TraceFinalResponse response={finalResponse} />}
                {/* The final response is the data of a completed run: showing the raw payload as well would repeat it. */}
                {eventData !== undefined && !(finalResponse && !finalResponse.assembled) && (
                  <div data-testid="trace-event-data">
                    <LariCodeBlock
                      className="code-block"
                      label="Event data"
                      code={typeof eventData === 'string' ? eventData : JSON.stringify(eventData, null, 2)}
                    />
                  </div>
                )}
              </>}
      </Flex>
    </TraceEventRow>
  );
}

/**
 * A run of consecutive identical streaming steps (for example many "Output
 * produced" deltas) shown as one row with a count. Every step stays reachable
 * by expanding the row.
 */
function TraceStepGroupRow({ steps }: { steps: TraceStep[] }) {
  const timeOf = useEventTime();
  const { formatDate } = useFormatters();
  const [isOpen, setIsOpen] = useState(false);
  const first = steps[0];
  const last = steps[steps.length - 1];
  const label = `${first.title} (${steps.length})`;
  const streamTypes = [...new Set(steps.map((step) => step.type))];
  const streamContent = (type: AgentRunEventType) => steps
    .filter((step) => step.type === type)
    .map(streamTextOf)
    .join('');
  const times = timeOf(first);

  return (
    <TraceEventRow
      testId="trace-step-group"
      icon={traceStepIcon(first)}
      title={first.title}
      badge={<Tag aria-label={`${steps.length} events`}>x{steps.length}</Tag>}
      time={`${times.time} to ${formatDate(last.timestamp, 'time')}`}
      timeTitle={`${times.timeTitle}-#${last.sequence}`}
      toggle={{ open: isOpen, onToggle: () => setIsOpen((open) => !open), label: `${isOpen ? 'Collapse' : 'Expand'} ${label}` }}
    >
      <Flex vertical gap="small">
        {streamTypes.map((type) => <div key={type}>
          <div data-testid="trace-stream-content">
            <LariCodeBlock
              className="code-block"
              label={type === AgentRunEventType.ReasoningDeltaProduced ? 'Reasoning' : 'Output'}
              code={streamContent(type)}
            />
          </div>
        </div>)}
      </Flex>
    </TraceEventRow>
  );
}

const STATE_TAG: Partial<Record<RunTrace['state'], { tone: LariStatusTone; label: string }>> = {
  streaming: { tone: 'info', label: 'Running' },
  'awaiting-approval': { tone: 'warning', label: 'Awaiting approval' },
  completed: { tone: 'success', label: 'Completed' },
  failed: { tone: 'error', label: 'Failed' },
  cancelled: { tone: 'neutral', label: 'Cancelled' },
  finished: { tone: 'neutral', label: 'Finished' },
};

/**
 * One agent's own steps, plus a nested, independently collapsible section
 * per delegation it started -- the tree `buildTraceTree` already computes,
 * rendered recursively instead of the previous flat
 * `<ol>` + "Open delegated run" navigate-away link. `depth` only drives the
 * CSS indent; there is no hard limit on nesting.
 */
function TraceNode({
  node,
  onOpenRun,
  onDecideApproval,
  showDays,
}: {
  node: TraceTreeNode;
  onOpenRun?: (runId: string) => void;
  onDecideApproval?: (runId: string, toolCallId: string, approved: boolean) => Promise<void>;
  /** True when the run crosses midnight: the date then heads each day. A one-day run has one date, above the whole trace. */
  showDays: boolean;
}) {
  const dayOf = useDayLabel();
  // The run's own output events, for a run that completed before its completion event carried the final response.
  const assembledOutput = assembleOutputText(node.steps);
  let previousDay: string | undefined;
  return (
    <>
      {node.steps.length > 0 && (
        <div className="trace-node__steps">
          {groupTraceSteps(node.steps).map((item) => {
            const day = dayOf(item.steps[0]);
            const separator = showDays && day !== previousDay ? <TraceDateSeparator key={`day-${item.steps[0].id}`} label={day} /> : null;
            previousDay = day;
            const row = item.kind === 'group'
              ? <TraceStepGroupRow key={item.steps[0].id} steps={item.steps} />
              : item.kind === 'tool'
                ? <TraceToolCallGroupRow key={item.steps[0].id} steps={item.steps} onDecideApproval={onDecideApproval} />
                : <TraceStepRow key={item.steps[0].id} step={item.steps[0]} assembledOutput={assembledOutput} onDecideApproval={onDecideApproval} />;
            return separator ? [separator, row] : row;
          })}
        </div>
      )}
      {node.children.map((child) => (
        <DelegationSection
          key={child.runId}
          node={child}
          onOpenRun={onOpenRun}
          onDecideApproval={onDecideApproval}
          showDays={showDays}
        />
      ))}
    </>
  );
}

function DelegationSection({
  node,
  onOpenRun,
  onDecideApproval,
  showDays,
}: {
  node: TraceTreeNode;
  onOpenRun?: (runId: string) => void;
  onDecideApproval?: (runId: string, toolCallId: string, approved: boolean) => Promise<void>;
  showDays: boolean;
}) {
  const [isOpen, setIsOpen] = useState(true);

  return (
    <Card
      size="small"
      data-testid="trace-delegation-section"
      className="trace-delegation-section"
      title={<Space><TopologyIcon /><Typography.Text strong>{node.agentName || 'Delegated agent'}</Typography.Text></Space>}
      extra={<Button type="text" icon={<DownOutlined rotate={isOpen ? 180 : 0} />} onClick={() => setIsOpen((open) => !open)} aria-expanded={isOpen} aria-label={`${isOpen ? 'Collapse' : 'Expand'} delegation to ${node.agentName || 'delegated agent'}`} />}
    >
      {isOpen && (
        <Flex vertical gap="small">
          {node.steps.length === 0 && node.children.length === 0 && (
            <Typography.Paragraph>No events recorded for this delegation yet.</Typography.Paragraph>
          )}
          <TraceNode node={node} onOpenRun={onOpenRun} onDecideApproval={onDecideApproval} showDays={showDays} />
          <Flex align="center" gap="small" wrap>
            <Button
              type="link"
              icon={<TopologyIcon />}
              onClick={() => onOpenRun?.(node.runId)}
              aria-label={`Open standalone trace for ${node.agentName || 'delegated agent'}`}
            >
              Open standalone trace
            </Button>
            <LariCopyChip value={node.runId} label="run id" />
          </Flex>
        </Flex>
      )}
    </Card>
  );
}

/** The figures of the whole run, derived from its events: a figure no event carries is not shown. */
function TraceSummaryStrip({ steps, rootRunId }: { steps: TraceStep[]; rootRunId: string }) {
  const { formatMoney, formatPreciseMoney, formatDate } = useFormatters();
  const summary = summarizeTrace(steps, rootRunId);
  const cost = summary.costs
    .map(({ amount, currency }) => (amount >= 0.01 ? formatMoney(amount, currency) : formatPreciseMoney(amount, currency)))
    .join(' + ');
  const facts: { label: string; value: string }[] = [];
  if (summary.durationMs !== undefined) facts.push({ label: 'Duration', value: formatRunDuration(summary.durationMs) || '-' });
  if (cost) facts.push({ label: 'Cost', value: cost });
  if (summary.models.length > 0) facts.push({ label: summary.models.length === 1 ? 'Model' : 'Models', value: summary.models.join(', ') });
  facts.push({ label: 'Tool calls', value: String(summary.toolCalls) });
  if (summary.startedAt) facts.push({ label: 'Started', value: formatDate(summary.startedAt) });
  return (
    <dl className="trace-summary" aria-label="Run summary" data-testid="trace-summary">
      {facts.map((fact) => (
        <div key={fact.label} className="trace-summary__fact">
          <dt>{fact.label}</dt>
          <dd>{fact.value}</dd>
        </div>
      ))}
    </dl>
  );
}

export function RunTraceView({
  runId,
  onBack,
  onOpenRun,
  onDecideApproval,
}: {
  runId: string;
  onBack?: () => void;
  onOpenRun?: (runId: string) => void;
  onDecideApproval?: (runId: string, toolCallId: string, approved: boolean) => Promise<void>;
}) {
  const { accessToken } = useAuth();
  const { trace, status, error, reconnect } = useRunTrace(runId, accessToken);
  const [copied, setCopied] = useState(false);
  const { formatDate } = useFormatters();
  // One date above a one-day trace; a run that crosses midnight heads each day instead.
  const days = [...new Set(trace.steps.map((step) => formatDate(step.timestamp, 'date')))];
  const spansDays = days.length > 1;
  // The registry's trail names the group of the Agent Runs entry; without a host the trace starts at Agent Runs.
  const trail = useNavigationTrail();
  const breadcrumb = [
    ...trail.slice(0, -1),
    { label: 'Agent Runs', onClick: onBack },
    { label: 'Run trace' },
  ];

  const copyAsJson = () => {
    // Deterministic export for support/debugging. The payload is
    // exactly the projected trace (raw events included) — it never touches
    // credentials/tokens, only run event data already visible in the UI.
    const payload = JSON.stringify(trace, null, 2);
    navigator.clipboard?.writeText(payload).then(() => {
      setCopied(true);
      window.setTimeout(() => setCopied(false), 2000);
    }).catch(() => undefined);
  };

  return (
    <Flex vertical gap="large" className="run-trace">
      <LariPageHeader
        breadcrumb={breadcrumb}
        title="Run trace"
        subtitle={<LariCopyChip value={runId} label="run id" />}
        status={(STATE_TAG[trace.state] || trace.steps.length > 0) ? (
          <Space size="small">
            {STATE_TAG[trace.state] && (
              <LariStatusTag status={STATE_TAG[trace.state]!.label} tone={STATE_TAG[trace.state]!.tone} />
            )}
            {trace.steps.length > 0 && (
              <Typography.Text type="secondary">{trace.steps.length} events</Typography.Text>
            )}
          </Space>
        ) : undefined}
        extra={(
          <Space wrap>
            {(trace.rootRunId && trace.rootRunId !== runId) && (
              <Button icon={<BranchesOutlined />} onClick={() => onOpenRun?.(trace.rootRunId!)}>
                Open root run
              </Button>
            )}
            {(trace.parentRunId && trace.parentRunId !== runId) && (
              <Button icon={<BranchesOutlined />} onClick={() => onOpenRun?.(trace.parentRunId!)}>
                Open parent run
              </Button>
            )}
            <Button icon={<CopyOutlined />} onClick={copyAsJson}>
              {copied ? 'Copied!' : 'Copy trace as JSON'}
            </Button>
          </Space>
        )}
      />

      {status === 'connecting' && trace.steps.length === 0 && (
        <LariLoader variant="page" label="Loading run trace" />
      )}

      {status === 'error' && (
        <Alert type="error" showIcon title={error || 'Could not load the run trace.'} action={<Button type="primary" size="small" icon={<ReloadOutlined />} onClick={reconnect}>Retry</Button>} />
      )}

      {status !== 'connecting' && status !== 'error' && trace.steps.length === 0 && (
        <EmptyState>
          No events recorded for this run yet.
        </EmptyState>
      )}

      {trace.steps.length > 0 && <TraceSummaryStrip steps={trace.steps} rootRunId={runId} />}

      {trace.steps.length > 0 && (
        <div className="trace-timeline">
          {!spansDays ? <TraceDateSeparator label={days[0]} /> : null}
          <TraceNode
            node={buildTraceTree(trace.steps, runId)}
            onOpenRun={onOpenRun}
            onDecideApproval={onDecideApproval}
            showDays={spansDays}
          />
        </div>
      )}
    </Flex>
  );
}

export default RunTraceView;

