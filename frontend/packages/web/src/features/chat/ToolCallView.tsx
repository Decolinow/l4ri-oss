import React, { useEffect, useState } from 'react';
import { Tooltip } from 'antd';
import { AlertCircle, CheckCircle2, Loader2, ShieldCheck } from 'lucide-react';
import { ToolCall } from '../../types';
import { LariCodeBlock } from '../../design-system/components/LariCodeBlock';
import { LariExpandableCard } from '../../design-system/components/LariExpandableCard';
import { LariStatusTag } from '../../design-system/components/LariStatusTag';
import { LariCopyChip } from '../../design-system/components/LariCopyChip';
import { lariIcons } from '../../design-system/icons/lariIcons';
import { toolDisplay } from '../approvals/toolDisplay';
import { formatToolResultForDisplay } from './formatToolResult';

/** A call with no arguments carries `{}` (or nothing); the block says so in words instead of showing an empty object. */
const hasNoArguments = (value: string | undefined): boolean => {
  const text = (value ?? '').trim();
  return text === '' || text === '{}' || text === 'null';
};

export const ToolCallView = ({ tool, onApprove, defaultOpen, displayLabel, compact }: {
  tool: ToolCall;
  onApprove?: (approved: boolean) => void | Promise<void>;
  defaultOpen?: boolean;
  displayLabel?: string;
  compact?: boolean;
}) => {
  const [isOpen, setIsOpen] = useState(defaultOpen ?? tool.status === 'pending_approval');
  const [isSubmitting, setIsSubmitting] = useState(false);
  const [submissionError, setSubmissionError] = useState<string | null>(null);
  useEffect(() => {
    if (tool.status === 'pending_approval') setIsOpen(true);
  }, [tool.status]);
  const status = {
    completed: { label: 'Completed', icon: <CheckCircle2 size={16} /> },
    failed: { label: 'Failed', icon: <AlertCircle size={16} /> },
    pending_approval: { label: 'Awaiting approval', icon: <ShieldCheck size={16} /> },
    executing: { label: 'Running', icon: <Loader2 size={16} className="spin" /> },
  }[tool.status];
  const display = toolDisplay(tool.toolName);
  const ParametersIcon = lariIcons.parameters;
  // The header names the tool the way a person knows it; the exposed id is one hover (header) or one copy (details) away.
  const heading = displayLabel || display.label || 'Tool';
  const title = display.technical && heading !== display.technical
    ? <Tooltip title={<>Tool id: <code>{display.technical}</code></>}><span>{heading}</span></Tooltip>
    : heading;
  const submitApproval = async (approved: boolean) => {
    if (!onApprove || isSubmitting) return;
    setIsSubmitting(true);
    setSubmissionError(null);
    try {
      await onApprove(approved);
    } catch (error) {
      // Keep the card actionable when the API is temporarily unavailable.
      setSubmissionError(error instanceof Error ? error.message : 'Could not record the decision.');
      setIsSubmitting(false);
    }
  };

  return <LariExpandableCard className={`tool-card tool-card--${tool.status}${compact ? ' tool-card--compact' : ''}`} title={title} subtitle={tool.agentName ? `${tool.agentName} · Tool` : 'Tool'} icon={status.icon} status={<LariStatusTag status={tool.status} labels={{ [tool.status]: status.label }} />} open={isOpen || tool.status === 'pending_approval'} onOpenChange={(nextOpen) => {
    if (tool.status !== 'pending_approval') setIsOpen(nextOpen);
  }}>
    <div className="tool-card__details">
      {display.technical && display.technical !== heading && <div className="tool-card__id"><span>Tool id</span><LariCopyChip value={display.technical} label="tool id" /></div>}
      {hasNoArguments(tool.arguments)
        ? <div className="tool-card__empty-params"><ParametersIcon /><span>Parameters</span><span className="tool-card__empty-params-value">No parameters</span></div>
        : <LariCodeBlock className="code-block" label={<><ParametersIcon /> Parameters</>} code={tool.arguments} />}
      {tool.result && <LariCodeBlock className="code-block code-block--result" label={<><CheckCircle2 size={13} /> Result</>} code={formatToolResultForDisplay(tool.result)} />}
      {tool.status === 'pending_approval' && onApprove && <div className="approval"><div className="approval__copy"><ShieldCheck size={18} /><span>{isSubmitting ? 'Recording your decision and continuing…' : 'This action needs your confirmation before continuing.'}</span></div>{submissionError && <div className="approval__error" role="alert">{submissionError}</div>}<div className="approval__actions"><button type="button" className="button button--ghost" disabled={isSubmitting} onClick={() => void submitApproval(false)}>Deny</button><button type="button" className="button button--primary" disabled={isSubmitting} onClick={() => void submitApproval(true)}>{isSubmitting ? 'Continuing…' : 'Approve'}</button></div></div>}
    </div>
  </LariExpandableCard>;
};
