import React, { createContext, useContext, useState } from 'react';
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
  isTerminalTraceState,
  opaqueToolIdOf,
  rootFinalResponse,
  streamTextOf,
  summarizeTrace,
  summarizeTraceUsage,
  traceAgentName,
  TraceTreeNode,
} from './traceProjection';
import { isNotDone } from './runOutcome';
import { MarkdownContent } from '../chat/MarkdownContent';
import { Alert, Button, Card, Flex, Space, Tag, Typography } from 'antd';
import { LariLoader } from '../../design-system/components/LariLoader';
import { LariStatusTag } from '../../design-system/components/LariStatusTag';
import { LariCopyChip } from '../../design-system/components/LariCopyChip';
import { LariTechnicalDetails } from '../../design-system/components/LariTechnicalDetails';
import { LariCodeBlock } from '../../design-system/components/LariCodeBlock';
import type { LariStatusTone } from '../../utils/labels';
import { LariPageHeader } from '../../design-system/layouts';
import { BranchesOutlined, CopyOutlined, DownOutlined, ReloadOutlined } from '@ant-design/icons';
import {
  agentDisplayName,
  localizeTraceDetail,
  TraceDateSeparator,
  TraceEventRow,
  traceRowTone,
  traceStepIcon,
} from './TraceEventRow';
import { formatRunDuration } from './runHistoryQuery';
import { useAdminFormatters } from '../../hooks/useFormatters';
import { showsInReais, useUsdToBrlRate } from '../../utils/reais';
import { API_URL } from '../../services/http/api';
import { msg, t, tn } from '../../i18n';
import { useCanUse } from '../admin/useCanUse';
import { PERMISSIONS } from '../admin/adminPermissions';
import { forkPoints } from './runFork';
import { RunForkButton } from './RunForkButton';

/** What "Redo from here" needs under a step; null where the run cannot be repeated (running, a sub-run, no permission). */
const ForkContext = createContext<{ points: Map<number, string[]>; runId: string; onForked?: (runId: string) => void } | null>(null);

const TopologyIcon = lariIcons.topology;

/** The text of the answer the page shows above the timeline, so its completion row does not print the same text again. */
const AnswerAboveContext = createContext<string | undefined>(undefined);

/** The time of an event inside the line (the date is the separator above), and its full date and sequence for the tooltip. */
function useEventTime() {
  const { formatDate } = useAdminFormatters();
  return (step: TraceStep) => ({
    time: formatDate(step.timestamp, 'time'),
    timeTitle: `${formatDate(step.timestamp)} · #${step.sequence}`,
  });
}

/** The day of an event, as the separator prints it. */
function useDayLabel() {
  const { formatDate } = useAdminFormatters();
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
  onDecideApproval?: (runId: string, toolCallId: string, approved: boolean, reason?: string) => Promise<void>;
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
    toolName: friendlyToolName(String(startData.toolName || finalData.toolName || t('Tool'))),
    arguments: args === undefined || args === null
      ? t('Input was not recorded for this event.')
      : typeof args === 'string' ? args : JSON.stringify(args, null, 2),
    ...(typeof finalData.argumentsSummary === 'string' && finalData.argumentsSummary ? { argumentsSummary: finalData.argumentsSummary } : {}),
    ...(finalData.argumentsTruncated === true ? { argumentsTruncated: true } : {}),
    ...(Array.isArray(finalData.argumentsTruncatedFields) && finalData.argumentsTruncatedFields.length > 0
      ? { argumentsTruncatedFields: finalData.argumentsTruncatedFields.filter((path: unknown): path is string => typeof path === 'string') }
      : {}),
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
      ? (approved, values) => (values?.reason ? onDecideApproval(runId, toolCallId, approved, values.reason) : onDecideApproval(runId, toolCallId, approved))
      : undefined}
  />;
}

/** The full id of a tool the runtime knew only by its id: the title carries the short name, the chip the value. */
function ToolIdChip({ step }: { step: TraceStep }) {
  const id = opaqueToolIdOf(step.event);
  return id ? <LariCopyChip value={id} label={t('tool id')} className="trace-event__chip" /> : null;
}

function TraceToolCallGroupRow({
  steps,
  onDecideApproval,
}: {
  steps: TraceStep[];
  onDecideApproval?: (runId: string, toolCallId: string, approved: boolean, reason?: string) => Promise<void>;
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
      badge={<Tag>{tn(steps.length, '{count} event', '{count} events', { count: steps.length })}</Tag>}
      duration={Number.isFinite(elapsed) && steps.length > 1 ? formatRunDuration(elapsed) : undefined}
      {...timeOf(first)}
      toggle={{ open: isOpen, onToggle: () => setIsOpen((open) => !open), label: isOpen ? t('Collapse {title}', { title: last.title }) : t('Expand {title}', { title: last.title }) }}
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
        {t('Skill')} <code>{data.skillKey ?? t('unknown')}</code> {t('was read; its tools are now available for the rest of this run.')}
      </Typography.Paragraph>
      {grantedToolNames.length > 0 && (
        <ul aria-label={t('Granted tools')} className="lari-u-margin-0 lari-u-padding-left-20px">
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
        <ul aria-label={t('Produced files')} className="lari-u-margin-0 lari-u-padding-left-20px">
          {files.map((file) => (
            <li key={file.fileId}>
              <Button type="link" onClick={() => void download(file)} aria-label={t('Download {name}', { name: file.name })}>{file.name}</Button>
              {typeof file.bytes === 'number' && <Typography.Text type="secondary"> {t('{bytes} bytes', { bytes: file.bytes })}</Typography.Text>}
              {failedId === file.fileId && <Typography.Text type="danger" role="alert"> {t('The download failed or the file has expired.')}</Typography.Text>}
            </li>
          ))}
        </ul>
      )}
      {skipped.length > 0 && (
        <ul aria-label={t('Files not kept')} className="lari-u-margin-0 lari-u-padding-left-20px">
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
  'awaiting-input': 'warning',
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
  const { formatNumber } = useAdminFormatters();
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
        <Typography.Text strong>{t('Answer')}</Typography.Text>
        <Button
          type="text"
          size="small"
          icon={<CopyOutlined aria-hidden />}
          aria-label={t('Copy final response')}
          onClick={(event) => { event.stopPropagation(); void copy(); }}
        >
          {copied ? t('Copied!') : t('Copy')}
        </Button>
      </Flex>
      <div data-testid="trace-final-response-text" className="lari-u-overflow-wrap-anywhere lari-u-overflow-auto lari-u-max-height-320px">
        <MarkdownContent markdown={response.text} />
      </div>
      {response.truncated && (
        <Typography.Text type="secondary" data-testid="trace-final-response-clipped">
          {t('Clipped: showing the first {shown} of {total} characters. The chat keeps the whole answer.', { shown: formatNumber(response.text.length), total: formatNumber(response.characters) })}
        </Typography.Text>
      )}
      {response.cutOff && (
        <Typography.Text type="warning" data-testid="trace-final-response-cut-off">
          {t('Incomplete: the model reached its length limit.')}
        </Typography.Text>
      )}
      {response.assembled && (
        <Typography.Text type="secondary" data-testid="trace-final-response-assembled">
          {t('Assembled from the output events of this run.')}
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
  onDecideApproval?: (runId: string, toolCallId: string, approved: boolean, reason?: string) => Promise<void>;
}) {
  const timeOf = useEventTime();
  const answerAbove = useContext(AnswerAboveContext);
  const fullResponse = finalResponseOf(step, assembledOutput);
  // The answer of the run is shown above the timeline; its completion row then keeps a plain line and does not repeat it.
  const finalResponse = fullResponse && fullResponse.text === answerAbove ? undefined : fullResponse;
  // A completed run opens on its answer: it is what the trace is read for.
  const [isOpen, setIsOpen] = useState(finalResponse !== undefined);
  const usdToBrl = useUsdToBrlRate();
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
  const detail = localizeTraceDetail(step, usdToBrl);

  return (
    <TraceEventRow
      testId="trace-step"
      icon={traceStepIcon(step)}
      tone={traceRowTone(step)}
      title={step.title}
      summary={isToolStep ? undefined : detail}
      {...timeOf(step)}
      toggle={expandable ? { open: isOpen, onToggle: () => setIsOpen((open) => !open), label: isOpen ? t('Collapse {title}', { title: step.title }) : t('Expand {title}', { title: step.title }) } : undefined}
    >
      <Flex vertical gap="small">
        {isToolStep
          ? <div><ToolIdChip step={step} /><TraceToolStep steps={[step]} onDecideApproval={onDecideApproval} /></div>
          : isSkillActivationStep
            ? <TraceSkillActivatedStep step={step} />
            : isCliArtifactStep
              ? <TraceArtifactFiles step={step} />
              : <>
                {detail && <Typography.Paragraph>{detail}</Typography.Paragraph>}
                {finalResponse && <TraceFinalResponse response={finalResponse} />}
                {/* The final response is the data of a completed run: showing the raw payload as well would repeat it. */}
                {eventData !== undefined && !(fullResponse && !fullResponse.assembled) && (
                  <div data-testid="trace-event-data">
                    <LariCodeBlock
                      className="code-block"
                      label={t('Event data')}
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
  const { formatDate } = useAdminFormatters();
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
      badge={<Tag aria-label={tn(steps.length, '{count} event', '{count} events', { count: steps.length })}>x{steps.length}</Tag>}
      time={t('{from} to {to}', { from: times.time, to: formatDate(last.timestamp, 'time') })}
      timeTitle={`${times.timeTitle}-#${last.sequence}`}
      toggle={{ open: isOpen, onToggle: () => setIsOpen((open) => !open), label: isOpen ? t('Collapse {title}', { title: label }) : t('Expand {title}', { title: label }) }}
    >
      <Flex vertical gap="small">
        {streamTypes.map((type) => <div key={type}>
          <div data-testid="trace-stream-content">
            <LariCodeBlock
              className="code-block"
              label={type === AgentRunEventType.ReasoningDeltaProduced ? t('Reasoning') : t('Output')}
              code={streamContent(type)}
            />
          </div>
        </div>)}
      </Flex>
    </TraceEventRow>
  );
}

const STATE_TAG: Partial<Record<RunTrace['state'], { tone: LariStatusTone; label: string }>> = {
  streaming: { tone: 'info', label: msg('Running') },
  'awaiting-approval': { tone: 'warning', label: msg('Awaiting approval') },
  'awaiting-input': { tone: 'warning', label: msg('Awaiting answer') },
  completed: { tone: 'success', label: msg('Completed') },
  failed: { tone: 'error', label: msg('Failed') },
  cancelled: { tone: 'neutral', label: msg('Cancelled') },
  finished: { tone: 'neutral', label: msg('Finished') },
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
  onDecideApproval?: (runId: string, toolCallId: string, approved: boolean, reason?: string) => Promise<void>;
  /** True when the run crosses midnight: the date then heads each day. A one-day run has one date, above the whole trace. */
  showDays: boolean;
}) {
  const dayOf = useDayLabel();
  const fork = useContext(ForkContext);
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
            const point = fork && item.steps.find((step) => fork.points.has(step.sequence)
              && (!step.event.runId || step.event.runId === fork.runId) && !step.event.sourceRunId);
            const button = point
              ? <RunForkButton key={`fork-${point.id}`} runId={fork.runId} fromSequence={point.sequence} laterTools={fork.points.get(point.sequence)!} onForked={fork.onForked} />
              : null;
            return [separator, row, button];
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

function waitsOnSomeone(node: TraceTreeNode): boolean {
  return node.steps.some((step) => step.outcome === 'awaiting-approval' || step.outcome === 'awaiting-input')
    || node.children.some(waitsOnSomeone);
}

function DelegationSection({
  node,
  onOpenRun,
  onDecideApproval,
  showDays,
}: {
  node: TraceTreeNode;
  onOpenRun?: (runId: string) => void;
  onDecideApproval?: (runId: string, toolCallId: string, approved: boolean, reason?: string) => Promise<void>;
  showDays: boolean;
}) {
  // Closed until asked for; a delegation that waits on a person opens by itself.
  const [chosen, setIsOpen] = useState<boolean>();
  const isOpen = chosen ?? waitsOnSomeone(node);
  const name = node.agentName ? agentDisplayName(node.agentName) : undefined;

  return (
    <Card
      size="small"
      data-testid="trace-delegation-section"
      className="trace-delegation-section"
      title={<Space><TopologyIcon aria-hidden /><Typography.Text strong>{name || t('Delegated agent')}</Typography.Text></Space>}
      extra={<Button type="text" icon={<DownOutlined aria-hidden rotate={isOpen ? 180 : 0} />} onClick={() => setIsOpen(!isOpen)} aria-expanded={isOpen} aria-label={isOpen
        ? t('Collapse delegation to {agent}', { agent: name || t('delegated agent') })
        : t('Expand delegation to {agent}', { agent: name || t('delegated agent') })} />}
    >
      {isOpen && (
        <Flex vertical gap="small">
          {node.steps.length === 0 && node.children.length === 0 && (
            <Typography.Paragraph>{t('No events recorded for this delegation yet.')}</Typography.Paragraph>
          )}
          <TraceNode node={node} onOpenRun={onOpenRun} onDecideApproval={onDecideApproval} showDays={showDays} />
          <Flex align="center" gap="small" wrap>
            <Button
              type="link"
              icon={<TopologyIcon aria-hidden />}
              onClick={() => onOpenRun?.(node.runId)}
              aria-label={t('Open standalone trace for {agent}', { agent: name || t('delegated agent') })}
            >
              {t('Open standalone trace')}
            </Button>
            <LariCopyChip value={node.runId} label={t('run id')} />
          </Flex>
        </Flex>
      )}
    </Card>
  );
}

/** The figures of the whole run, derived from its events: a figure no event carries is not shown. */
function TraceSummaryStrip({ steps, rootRunId }: { steps: TraceStep[]; rootRunId: string }) {
  const { formatCost, formatCostExact, formatDate } = useAdminFormatters();
  const summary = summarizeTrace(steps, rootRunId);
  const usdToBrl = useUsdToBrlRate();
  const cost = summary.costs.map(({ amount, currency }) => (showsInReais(currency, usdToBrl) ? formatCost(amount * usdToBrl, 'BRL') : formatCost(amount, currency))).join(' + ');
  const exactCost = summary.costs.map(({ amount, currency }) => formatCostExact(amount, currency)).join(' + ');
  const facts: { label: string; value: string; title?: string }[] = [];
  if (summary.durationMs !== undefined) facts.push({ label: t('Duration'), value: formatRunDuration(summary.durationMs) || '-' });
  if (cost) facts.push({ label: t('Cost'), value: cost, title: exactCost });
  if (summary.models.length > 0) facts.push({ label: summary.models.length === 1 ? t('Model') : t('Models'), value: summary.models.join(', ') });
  facts.push({ label: t('Tool calls'), value: String(summary.toolCalls) });
  if (summary.startedAt) facts.push({ label: t('Started'), value: formatDate(summary.startedAt) });
  return (
    <dl className="trace-summary" aria-label={t('Run summary')} data-testid="trace-summary">
      {facts.map((fact) => (
        <div key={fact.label} className="trace-summary__fact">
          <dt>{fact.label}</dt>
          <dd title={fact.title}>{fact.value}</dd>
        </div>
      ))}
    </dl>
  );
}

/** The usage of the whole run: tokens by kind, the estimated cost and the weight cache reads count with against a token budget. */
function TraceUsagePanel({ steps, rootRunId }: { steps: TraceStep[]; rootRunId: string }) {
  const { formatNumber } = useAdminFormatters();
  const usage = summarizeTraceUsage(steps, rootRunId);
  if (!usage) return null;
  // The cost is in the summary strip above; this panel adds it only to say there is none to show.
  const hasCost = usage.costs.length > 0;
  // Every call reported nothing: a count of zero would read as "free", so the panel says the provider gave no figure.
  const allUnreported = usage.unreportedCalls === usage.calls;
  const count = (value: number) => (allUnreported ? t('Not reported') : formatNumber(value));
  const weights = usage.cacheReadWeights.map((weight) => `${formatNumber(Math.round(weight * 1000) / 10)}%`).join(', ');
  const facts: { label: string; value: string }[] = [
    { label: t('Model calls'), value: formatNumber(usage.calls) },
    { label: t('Input tokens'), value: count(usage.inputTokens) },
    { label: t('Output tokens'), value: count(usage.outputTokens) },
  ];
  if (!allUnreported && usage.unreportedCalls > 0) facts.push({ label: t('Calls with no usage reported'), value: formatNumber(usage.unreportedCalls) });
  if (usage.cacheReadTokens > 0) facts.push({ label: t('Cache read tokens'), value: formatNumber(usage.cacheReadTokens) });
  if (usage.cacheWriteTokens > 0) facts.push({ label: t('Cache write tokens'), value: formatNumber(usage.cacheWriteTokens) });
  if (usage.reasoningTokens > 0) facts.push({ label: t('Thinking tokens'), value: formatNumber(usage.reasoningTokens) });
  if (weights) facts.push({ label: t('Cache read weight'), value: weights });
  if (usage.budgetTokens !== undefined) facts.push({ label: t('Budget tokens'), value: formatNumber(usage.budgetTokens) });
  if (!hasCost) facts.push({ label: t('Estimated cost'), value: t('No price') });
  if (usage.unpricedCalls > 0 && hasCost) facts.push({ label: t('Unpriced calls'), value: formatNumber(usage.unpricedCalls) });
  return (
    <dl className="trace-summary" aria-label={t('Run usage')} data-testid="trace-usage">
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
  onDecideApproval?: (runId: string, toolCallId: string, approved: boolean, reason?: string) => Promise<void>;
}) {
  const { accessToken } = useAuth();
  const { trace, status, error, reconnect } = useRunTrace(runId, accessToken);
  const [copied, setCopied] = useState(false);
  const { formatDate } = useAdminFormatters();
  const rawAgentName = traceAgentName(trace.steps, runId);
  const agentName = rawAgentName ? agentDisplayName(rawAgentName) : undefined;
  const startedAt = trace.steps[0]?.timestamp;
  const runName = !agentName
    ? undefined
    : startedAt ? t('{agent} run, {date}', { agent: agentName, date: formatDate(startedAt, 'datetime') }) : t('{agent} run', { agent: agentName });
  const answer = rootFinalResponse(trace.steps, runId);
  // Ending well is not the same as doing what was asked.
  const stateTag = trace.state === 'completed' && isNotDone(trace.steps, answer?.text)
    ? { tone: 'warning' as const, label: msg('Not done') }
    : STATE_TAG[trace.state];
  const canUse = useCanUse();
  const finished = isTerminalTraceState(trace.state);
  const fork = finished && !trace.parentRunId && canUse(PERMISSIONS.runsFork) && canUse(PERMISSIONS.runsExecute)
    ? { points: forkPoints(trace.steps, runId), runId, onForked: onOpenRun }
    : null;
  const question = trace.steps.find((step) => step.type === AgentRunEventType.RunStarted
    && (!step.event.runId || step.event.runId === runId)
    && typeof step.event.data?.input === 'string' && step.event.data.input.trim());
  // While there is no answer (running, waiting, failed) the events are what there is to read, so they start open.
  const detailsOpen = !answer;
  // One date above a one-day trace; a run that crosses midnight heads each day instead.
  const days = [...new Set(trace.steps.map((step) => formatDate(step.timestamp, 'date')))];
  const spansDays = days.length > 1;
  // The registry's trail names the group of the Run history entry; without a host the trace starts at Run history.
  const trail = useNavigationTrail();
  const breadcrumb = [
    ...trail.slice(0, -1),
    { label: t('Run history'), onClick: onBack },
    { label: t('Run trace') },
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
        title={t('Run trace')}
        subtitle={runName
          ? (
            <Space size="small" wrap>
              <Typography.Text data-testid="trace-run-name">{runName}</Typography.Text>
              <LariTechnicalDetails summary={t('Run id')}><LariCopyChip value={runId} label={t('run id')} /></LariTechnicalDetails>
            </Space>
          )
          : <LariCopyChip value={runId} label={t('run id')} />}
        status={(stateTag || trace.steps.length > 0) ? (
          <Space size="small">
            {stateTag && <LariStatusTag status={t(stateTag.label)} tone={stateTag.tone} />}
            {trace.steps.length > 0 && (
              <Typography.Text type="secondary">{tn(trace.steps.length, '{count} event', '{count} events', { count: trace.steps.length })}</Typography.Text>
            )}
          </Space>
        ) : undefined}
        extra={(
          <Space wrap>
            {(trace.rootRunId && trace.rootRunId !== runId) && (
              <Button icon={<BranchesOutlined aria-hidden />} onClick={() => onOpenRun?.(trace.rootRunId!)}>
                {t('Open root run')}
              </Button>
            )}
            {(trace.parentRunId && trace.parentRunId !== runId) && (
              <Button icon={<BranchesOutlined aria-hidden />} onClick={() => onOpenRun?.(trace.parentRunId!)}>
                {t('Open parent run')}
              </Button>
            )}
            <Button icon={<CopyOutlined aria-hidden />} onClick={copyAsJson}>
              {copied ? t('Copied!') : t('Copy trace as JSON')}
            </Button>
          </Space>
        )}
      />

      {status === 'connecting' && trace.steps.length === 0 && (
        <LariLoader variant="page" label={t('Loading run trace')} />
      )}

      {status === 'error' && (
        <Alert type="error" showIcon title={error || t('Could not load the run trace.')} action={<Button type="primary" size="small" icon={<ReloadOutlined aria-hidden />} onClick={reconnect}>{t('Retry')}</Button>} />
      )}

      {status !== 'connecting' && status !== 'error' && trace.steps.length === 0 && (
        <EmptyState>
          {t('No events recorded for this run yet.')}
        </EmptyState>
      )}

      {question && (
        <Card size="small" aria-label={t('Question')}>
          <Typography.Text strong>{t('Question')}</Typography.Text>
          <Typography.Paragraph className="lari-u-margin-0 lari-u-overflow-wrap-anywhere">{String(question.event.data?.input).replace(/<\/?[A-Z][A-Z_]{7,}>/g, '').trim()}</Typography.Paragraph>
        </Card>
      )}

      {answer && (
        <Card size="small" className="trace-answer" aria-label={t('Answer')}>
          <TraceFinalResponse response={answer} />
        </Card>
      )}

      {trace.steps.length > 0 && (
      <LariTechnicalDetails key={String(detailsOpen)} defaultOpen={detailsOpen} className="trace-details">
      <ForkContext.Provider value={fork}>
      <Flex vertical gap="large">
      {trace.steps.length > 0 && <TraceSummaryStrip steps={trace.steps} rootRunId={runId} />}

      {trace.steps.length > 0 && <TraceUsagePanel steps={trace.steps} rootRunId={runId} />}

      {trace.steps.length > 0 && (
        <AnswerAboveContext.Provider value={answer?.text}>
          <div className="trace-timeline">
            {!spansDays ? <TraceDateSeparator label={days[0]} /> : null}
            <TraceNode
              node={buildTraceTree(trace.steps, runId)}
              onOpenRun={onOpenRun}
              onDecideApproval={onDecideApproval}
              showDays={spansDays}
            />
          </div>
        </AnswerAboveContext.Provider>
      )}
      </Flex>
      </ForkContext.Provider>
      </LariTechnicalDetails>
      )}
    </Flex>
  );
}

export default RunTraceView;

