import { useState } from 'react';
import { Button } from 'antd';
import { ReloadOutlined } from '@ant-design/icons';
import type { AdminAgent } from '../../types';
import type { LariRowAction } from '../../design-system/components';
import { useLariConfirm } from '../../design-system/hooks';
import {
  NOT_CUSTOMIZED_REASON,
  RESET_LABEL,
  isCustomizedHostAgent,
  resetConfirmText,
  resetConfirmTitle,
} from './agentOverrides';
import { t } from '../../i18n';

/**
 * "Reset to default" in the editor footer (the destructive slot, left of Cancel and Save): enabled only when the host agent is customized, asks for confirmation (naming
 * the agent and the fields), then calls `onReset`, which removes the override and refreshes the list.
 */
export function ResetAgentButton({
  agent,
  onReset,
  disabled,
}: {
  agent: AdminAgent;
  onReset: (agent: AdminAgent) => Promise<void>;
  disabled?: boolean;
}) {
  const { confirm } = useLariConfirm();
  const [isResetting, setIsResetting] = useState(false);
  const customized = isCustomizedHostAgent(agent);

  const reset = async () => {
    if (!(await confirm(resetConfirmText(agent), { title: resetConfirmTitle(agent), confirmLabel: t(RESET_LABEL), danger: true }))) return;
    setIsResetting(true);
    try {
      await onReset(agent);
    } finally {
      setIsResetting(false);
    }
  };

  return (
    <Button
      type="text"
      danger
      icon={<ReloadOutlined aria-hidden />}
      onClick={() => void reset()}
      disabled={!customized || disabled}
      loading={isResetting}
      title={t(customized ? RESET_LABEL : NOT_CUSTOMIZED_REASON)}
    >
      {t(RESET_LABEL)}
    </Button>
  );
}

/** The same action for a table row (the row menu confirms with the same text). */
export function resetRowAction(agent: AdminAgent, onReset: (agent: AdminAgent) => Promise<void>): LariRowAction {
  const customized = isCustomizedHostAgent(agent);
  return {
    key: 'reset-to-default',
    label: t(RESET_LABEL),
    icon: <ReloadOutlined aria-hidden />,
    onClick: () => void onReset(agent),
    disabled: !customized,
    disabledReason: t(NOT_CUSTOMIZED_REASON),
    confirm: {
      title: resetConfirmTitle(agent),
      description: resetConfirmText(agent),
      okText: t(RESET_LABEL),
    },
  };
}
