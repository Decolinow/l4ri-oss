import React from 'react';
import type { LariApprovalExtra } from '../../app/frontend/frontendContracts';
import { useFrontendHost } from '../../app/frontend/frontendHostContext';

/** The host's own part of an approval (see `LariChatOptions.renderApprovalExtra`). */
export function ApprovalExtra(approval: LariApprovalExtra) {
  const render = useFrontendHost().chat?.renderApprovalExtra;
  if (!render) return null;
  try {
    return <>{render(approval)}</>;
  } catch {
    return null;
  }
}
