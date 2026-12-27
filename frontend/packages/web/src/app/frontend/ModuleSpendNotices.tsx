import React, { Fragment } from 'react';
import { useFrontendHost } from './frontendHostContext';

/** The limits that installed modules add next to the agent-run limit; draws nothing in a host where none adds one. */
export function ModuleSpendNotices() {
  const { registry, context } = useFrontendHost();
  return <>{(registry?.getSpendNotices(context) ?? []).map((notice) => <Fragment key={notice.id}>{notice.render(context)}</Fragment>)}</>;
}
