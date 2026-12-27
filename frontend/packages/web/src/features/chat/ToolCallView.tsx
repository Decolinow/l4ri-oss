import React, { useEffect, useRef, useState } from 'react';
import { Tooltip } from 'antd';
import { AlertCircle, Ban, CheckCircle2, Loader2, ShieldCheck } from 'lucide-react';
import { ToolCall } from '../../types';
import type { ApprovalValues } from '../../types/chat';
import { ApprovalAttestationFields, approvalComplete, reviewsItems, unreviewedArguments } from '../approvals/ApprovalAttestationFields';
import { ApprovalChanges } from '../approvals/ApprovalChanges';
import { ApprovalExtra } from '../approvals/ApprovalExtra';
import { ApprovalTarget, NoPreview, approvalIsBlind } from '../approvals/ApprovalTarget';
import { MemoryTarget } from '../approvals/MemoryTarget';
import { ApprovalEstimate } from './ApprovalEstimate';
import { LariCodeBlock } from '../../design-system/components/LariCodeBlock';
import { LariExpandableCard } from '../../design-system/components/LariExpandableCard';
import { LariStatusTag } from '../../design-system/components/LariStatusTag';
import { LariCopyChip } from '../../design-system/components/LariCopyChip';
import { LariTechnicalDetails } from '../../design-system/components/LariTechnicalDetails';
import { lariIcons } from '../../design-system/icons/lariIcons';
import { toolDisplay } from '../approvals/toolDisplay';
import { useFrontendHost } from '../../app/frontend/frontendHostContext';
import { formatToolResultForDisplay } from './formatToolResult';
import { MAX_DENY_REASON_LENGTH, MIN_DENY_REASON_LENGTH } from '../approvals/approvalsApi';
import { formatToolAnnotation } from './toolAnnotation';
import { approvalSentence, describeToolArguments, toolNameAsWords } from './approvalSummary';
import { ToolArgumentsView } from '../tool-arguments/ToolArgumentsView';
import { humanizeLabel, parseArgumentsObject } from '../tool-arguments/toolArguments';
import { agentDisplayName } from '../../utils/agentName';
import { t } from '../../i18n';
import '../touchTargets.css';
import { announce } from '../../utils/announce';
import { focusComposerIfLost, focusIsFree } from './approvalFocus';
import { decisionElementId } from './pendingDecisions';
import { SoleApproverAction } from './SoleApproverAction';

/** A call with no arguments carries `{}` (or nothing); the block says so in words instead of showing an empty object. */
const hasNoArguments = (value: string | undefined): boolean => {
  const text = (value ?? '').trim();
  return text === '' || text === '{}' || text === 'null';
};

/** A structured result is machine text, in English and full of ids: it stays at hand, closed. A sentence is shown as it is. */
const ResultBlock = ({ result }: { result: string }) => {
  const block = <LariCodeBlock className="code-block code-block--result" label={<><CheckCircle2 size={13} /> {t('Result')}</>} code={result} />;
  return /^\s*[[{]/.test(result) ? <LariTechnicalDetails summary={t('Result')}>{block}</LariTechnicalDetails> : block;
};

export const ToolCallView = ({ tool, onApprove, defaultOpen, displayLabel, compact, decision }: {
  tool: ToolCall;
  onApprove?: (approved: boolean, values?: ApprovalValues) => void | Promise<void>;
  defaultOpen?: boolean;
  displayLabel?: string;
  compact?: boolean;
  /** Drawn at the level of the message as a single surface, not as a collapsible card. */
  decision?: boolean;
}) => {
  const [isOpen, setIsOpen] = useState(defaultOpen ?? tool.status === 'pending_approval');
  const [isSubmitting, setIsSubmitting] = useState(false);
  // An accepted decision whose progress never arrives (a dropped stream) must not look like it is still being recorded.
  const [decisionAccepted, setDecisionAccepted] = useState(false);
  const [progressOverdue, setProgressOverdue] = useState(false);
  useEffect(() => {
    if (!decisionAccepted || tool.status !== 'pending_approval') return;
    const timer = window.setTimeout(() => setProgressOverdue(true), 30_000);
    return () => window.clearTimeout(timer);
  }, [decisionAccepted, tool.status]);
  const [submissionError, setSubmissionError] = useState<string | null>(null);
  // Deny asks why first, as the approvals screen does: the agent is told the reason.
  const [denying, setDenying] = useState(false);
  const [denyReason, setDenyReason] = useState('');
  const [opened, setOpened] = useState(false);
  const [attestation, setAttestation] = useState<ApprovalValues>({});
  useEffect(() => {
    if (tool.status === 'pending_approval') setIsOpen(true);
  }, [tool.status]);
  const status = {
    completed: { label: t('Completed'), icon: <CheckCircle2 size={16} /> },
    failed: { label: t('Failed'), icon: <AlertCircle size={16} /> },
    pending_approval: { label: t('Awaiting approval'), icon: <ShieldCheck size={16} /> },
    executing: { label: t('Running'), icon: <Loader2 size={16} className="spin" /> },
    rejected: { label: t('Rejected'), icon: <Ban size={16} /> },
    cancelled: { label: t('Not run'), icon: <Ban size={16} /> },
  }[tool.status];
  const display = toolDisplay(tool.toolName);
  const ParametersIcon = lariIcons.parameters;
  // The header names the tool the way a person knows it; the exposed id is one hover (header) or one copy (details) away.
  const heading = displayLabel || display.label || t('Tool');
  const title = display.technical && heading !== display.technical
    ? <Tooltip title={<>{t('Tool id:')} <code>{display.technical}</code></>}><span>{heading}</span></Tooltip>
    : heading;
  const awaitingDecision = tool.status === 'pending_approval' && !!onApprove;
  // A call that waits for a decision shows its arguments as readable content; a call whose tool shares none shows the summary line.
  const parsedArguments = tool.status === 'pending_approval' ? parseArgumentsObject(tool.arguments) : null;
  const structuredArguments = parsedArguments && Object.keys(parsedArguments).length > 0 ? parsedArguments : null;
  const unreviewed = unreviewedArguments(tool.approvalRequirement, structuredArguments);
  const showsReadableArguments = tool.status === 'pending_approval'
    && (structuredArguments !== null || !!tool.argumentsSummary || tool.argumentsTruncated === true);
  // The pause names what will happen: a label written for this call, else the tool and its most telling arguments.
  const nameArgument = useFrontendHost().chat?.nameApprovalArgument;
  const approvalArguments = awaitingDecision
    ? describeToolArguments(tool.arguments, nameArgument && ((key, value) => nameArgument({ toolName: tool.toolName, key, value })))
    : undefined;
  // Nothing is approved blind: without a preview, a call that names its target by id is opened first.
  const blind = tool.status === 'pending_approval' && approvalIsBlind(tool);
  const mustOpen = blind && !opened;
  const writtenLabel = formatToolAnnotation(tool.annotation, tool.arguments, tool.annotationText);
  const sentence = awaitingDecision
    ? approvalSentence({ toolLabel: toolNameAsWords(display.label || t('a tool')), annotation: writtenLabel, summary: approvalArguments?.summary ?? '' })
    : '';
  // A new decision is read aloud and takes a free focus; the focus goes to the question, never to a button that runs it.
  const approvalRef = useRef<HTMLDivElement>(null);
  const respondedRef = useRef(false);
  useEffect(() => {
    if (!awaitingDecision) return undefined;
    announce(sentence);
    if (focusIsFree()) approvalRef.current?.focus();
    return () => {
      if (respondedRef.current) window.setTimeout(focusComposerIfLost, 0);
    };
  // Only when the call starts or stops waiting: a translated sentence must not take the focus again.
  // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [awaitingDecision]);
  // State is read from the last render, so two clicks in one go would both pass it; the ref does not.
  const sendingRef = useRef(false);
  const submitApproval = async (approved: boolean, own?: ApprovalValues) => {
    if (!onApprove || isSubmitting || sendingRef.current) return;
    sendingRef.current = true;
    respondedRef.current = true;
    // The buttons are disabled while the decision is recorded; the focus stays on the card instead of falling to the page.
    approvalRef.current?.focus();
    setIsSubmitting(true);
    setSubmissionError(null);
    try {
      await onApprove(approved, !approved ? { reason: denyReason.trim() } : own ?? (tool.approvalRequirement ? attestation : undefined));
      setDecisionAccepted(true);
    } catch (error) {
      // Keep the card actionable when the API is temporarily unavailable.
      setSubmissionError(error instanceof Error ? error.message : t('Could not record the decision.'));
      setIsSubmitting(false);
      sendingRef.current = false;
      if (own) throw error;
    }
  };

  const changed = awaitingDecision ? tool.changedArguments ?? [] : [];
  const agents = [tool.delegatedBy, tool.agentName].filter((name): name is string => !!name).map(agentDisplayName).join(' › ');
  const body = (
    <div className="tool-card__details">
      {changed.length > 0 && <div className="approval-changed" role="group" aria-label={t('What changed')}>
        <strong>{t('What changed')}</strong>
        <dl>{changed.map((name) => {
          const value = structuredArguments?.[name];
          return <div key={name}><dt>{humanizeLabel(name)}</dt><dd>{value === undefined ? t('Taken out') : typeof value === 'string' ? value : JSON.stringify(value)}</dd></div>;
        })}</dl>
      </div>}
      {!decision && display.technical && display.technical !== heading && <LariTechnicalDetails summary={t('Identifiers')}><div className="tool-card__id"><span>{t('Tool id')}</span><LariCopyChip value={display.technical} label={t('tool id')} /></div></LariTechnicalDetails>}
      {reviewsItems(tool.approvalRequirement) && structuredArguments && !tool.argumentsTruncated
        // The review below lists the items, so only what is left of the arguments is shown here.
        ? unreviewed && <div className="approval-arguments"><ToolArgumentsView arguments={unreviewed} label={t('What will be sent')} /></div>
        : showsReadableArguments
        ? <div className="approval-arguments">
          <ToolArgumentsView
            arguments={structuredArguments}
            summary={tool.argumentsSummary}
            truncated={tool.argumentsTruncated}
            truncatedFields={tool.argumentsTruncatedFields}
            nameValue={nameArgument ? (key, value) => nameArgument({ toolName: tool.toolName, key, value }) : undefined}
            label={t('What will be sent')}
            foldEnglishInstructions
          />
          {structuredArguments && (
            <LariTechnicalDetails summary={t('Technical details')}>
              <LariCodeBlock className="code-block" label={<><ParametersIcon aria-hidden /> {t('Parameters')}</>} code={tool.arguments} />
            </LariTechnicalDetails>
          )}
        </div>
        : hasNoArguments(tool.arguments)
        ? <div className="tool-card__empty-params"><ParametersIcon aria-hidden /><span>{t('Parameters')}</span><span className="tool-card__empty-params-value">{t('No parameters')}</span></div>
        : awaitingDecision && approvalArguments && approvalArguments.rows.length > 0
          ? <div className="approval-arguments">
            <dl className="approval-arguments__list" aria-label={t('What will be sent')}>
              {approvalArguments.rows.map((row) => <div className="approval-arguments__row" key={row.label}><dt>{row.label}</dt><dd>{row.value}</dd></div>)}
            </dl>
            <LariTechnicalDetails summary={approvalArguments.hidden > 0 ? t('Technical details ({count} more)', { count: approvalArguments.hidden }) : t('Technical details')}>
              <LariCodeBlock className="code-block" label={<><ParametersIcon aria-hidden /> {t('Parameters')}</>} code={tool.arguments} />
            </LariTechnicalDetails>
          </div>
          : <LariCodeBlock className="code-block" label={<><ParametersIcon aria-hidden /> {t('Parameters')}</>} code={tool.arguments} />}
      {tool.result && <ResultBlock result={formatToolResultForDisplay(tool.result)} />}
      {tool.status === 'pending_approval' && onApprove && <div className="approval" ref={approvalRef} tabIndex={-1} role="group" aria-label={sentence}><div className="approval__copy"><ShieldCheck size={18} /><div className="approval__text">{(!decision || isSubmitting || progressOverdue) && <span className="approval__sentence">{progressOverdue ? t('Your decision was recorded, but no progress has arrived. Reload the page to see where it stands.') : isSubmitting ? t('Recording your decision and continuing…') : sentence}</span>}{!isSubmitting && <span className="approval__hint">{t('Nothing runs until you decide.')}</span>}<ApprovalEstimate toolName={tool.toolName} arguments={parsedArguments} />{tool.fromVoice && <span className="approval__hint">{t('Saying yes does not approve. Use the buttons on this screen.')}</span>}</div></div>{tool.approvalRequirement && <ApprovalAttestationFields requirement={tool.approvalRequirement} values={attestation} onChange={setAttestation} disabled={isSubmitting} arguments={parsedArguments} />}{/^delete[_ ]memory$/i.test(tool.toolName) && typeof parsedArguments?.memoryId === 'string' && <MemoryTarget memoryId={parsedArguments.memoryId} />}<ApprovalChanges changes={tool.changes} />{!/^delete[_ ]memory$/i.test(tool.toolName) && <ApprovalTarget toolName={tool.toolName} preview={tool.preview} />}{blind && <NoPreview />}{mustOpen && <button type="button" className="button button--ghost" onClick={() => setOpened(true)}>{t('Open the request')}</button>}{blind && opened && <LariCodeBlock className="code-block" label={<><ParametersIcon aria-hidden /> {t('Parameters')}</>} code={tool.arguments} />}<ApprovalExtra toolName={tool.toolName} arguments={parsedArguments} values={attestation} />{tool.requesterMayApprove === false && <div className="approval__hint">{t('You asked for this, so someone else has to approve it, on the To approve screen. You can still deny it.')}</div>}{submissionError && <div className="approval__error" role="alert">{submissionError}</div>}{denying && <label className="approval__reason"><span>{t('Why are you denying? (at least {min} characters)', { min: MIN_DENY_REASON_LENGTH })}</span><textarea value={denyReason} maxLength={MAX_DENY_REASON_LENGTH} rows={2} autoFocus disabled={isSubmitting} onChange={(event) => setDenyReason(event.target.value)} /></label>}<div className="approval__actions"><button type="button" className="button button--ghost" disabled={isSubmitting || (denying && denyReason.trim().length < MIN_DENY_REASON_LENGTH)} onClick={() => (denying ? void submitApproval(false) : setDenying(true))}>{t('Deny')}</button>{tool.requesterMayApprove === false && !tool.approvalRequirement && <SoleApproverAction approval={{ toolName: tool.toolName, arguments: structuredArguments, argumentsSummary: tool.argumentsSummary, argumentsTruncated: tool.argumentsTruncated, argumentsTruncatedFields: tool.argumentsTruncatedFields }} disabled={isSubmitting || mustOpen} onApprove={(code, reason) => submitApproval(true, { 'sole.code': code, 'sole.reason': reason })} />}{tool.requesterMayApprove !== false && <button type="button" className="button button--primary" disabled={isSubmitting || mustOpen || tool.preview?.missing || !approvalComplete(tool.approvalRequirement, attestation)} onClick={() => void submitApproval(true)}>{isSubmitting ? t('Continuing…') : t('Approve')}</button>}</div></div>}
    </div>
  );
  if (decision && tool.status === 'pending_approval') {
    return (
      <section className="decision-card" id={decisionElementId(tool.id)} tabIndex={-1} aria-label={t('Your decision')}>
        <h3 className="decision-card__title">{status.icon}{title}</h3>
        {agents && <p className="decision-card__what">{agents}</p>}
        {body}
      </section>
    );
  }

  return <LariExpandableCard className={`tool-card tool-card--${tool.status}${compact ? ' tool-card--compact' : ''}`} title={title} subtitle={tool.agentName ? `${agentDisplayName(tool.agentName)} · ${t('Tool')}` : t('Tool')} icon={status.icon} status={<LariStatusTag status={tool.status} labels={{ [tool.status]: status.label }} />} open={isOpen || tool.status === 'pending_approval'} onOpenChange={(nextOpen) => {
    if (tool.status !== 'pending_approval') setIsOpen(nextOpen);
  }}>
    {body}
  </LariExpandableCard>;
};
