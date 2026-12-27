import React from 'react';
import type { LariApprovalEstimate } from '../../app/frontend/frontendContracts';
import { useFrontendHost } from '../../app/frontend/frontendHostContext';
import { LariMoney } from '../../design-system/components/LariMoney';
import { t } from '../../i18n';

/** What the call is expected to cost and take, or that nothing said so: never silence before spending. */
export function ApprovalEstimate({ toolName, arguments: args }: { toolName: string; arguments: Record<string, unknown> | null }) {
  const estimateApproval = useFrontendHost().chat?.estimateApproval;
  let estimate: LariApprovalEstimate | null | undefined;
  try {
    estimate = estimateApproval?.({ toolName, arguments: args });
  } catch {
    estimate = null;
  }
  const cost = typeof estimate?.cost === 'number' && Number.isFinite(estimate.cost) && estimate.cost >= 0 ? estimate.cost : null;
  const minutes = typeof estimate?.seconds === 'number' && estimate.seconds > 0 ? Math.ceil(estimate.seconds / 60) : null;
  return (
    <span className="approval__hint">
      {cost === null
        ? t('Cost: not reported. This action gives no price estimate.')
        : cost === 0 ? t('No cost')
        : <>{t('Estimated cost')}: <LariMoney amount={cost} currency={estimate?.currency ?? 'USD'} /></>}
      {minutes !== null && ` · ${t('Estimated time: about {minutes} min', { minutes })}`}
    </span>
  );
}
