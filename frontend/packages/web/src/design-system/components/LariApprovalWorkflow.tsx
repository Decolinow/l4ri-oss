import React from 'react';
import { Button, Flex, Space, Steps } from 'antd';
import { LariStatusTag } from './LariStatusTag';
import { t } from '../../i18n';

export interface LariApprovalWorkflowProps {
  status: string;
  approved?: boolean;
  completed?: boolean;
  completeLabel?: string;
  approveLabel?: string;
  busy?: boolean;
  /** Set false when the surrounding row or card already shows the status, so it is not printed twice. */
  showStatus?: boolean;
  onApprove?: () => void;
  onComplete?: () => void;
  children?: React.ReactNode;
}

export function LariApprovalWorkflow({ status, approved = false, completed = false, completeLabel = t('Publish'), approveLabel = t('Approve'), busy = false, showStatus = true, onApprove, onComplete, children }: LariApprovalWorkflowProps) {
  const current = completed ? 2 : approved ? 1 : 0;
  return (
    <Flex vertical gap="middle" className="lari-approval-workflow lari-u-min-width-0">
      <Steps size="small" current={current} items={[{ title: t('Review') }, { title: t('Approve') }, { title: completeLabel }]} />
      {(showStatus || children) && <Space wrap>{showStatus && <LariStatusTag status={status} tone={completed ? 'success' : approved ? 'info' : 'warning'} />}{children}</Space>}
      <Space wrap>
        {!approved && !completed && onApprove && <Button onClick={onApprove} disabled={busy}>{approveLabel}</Button>}
        {approved && !completed && onComplete && <Button type="primary" onClick={onComplete} disabled={busy}>{completeLabel}</Button>}
      </Space>
    </Flex>
  );
}
