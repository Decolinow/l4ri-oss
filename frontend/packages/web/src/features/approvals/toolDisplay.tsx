import React from 'react';
import { Tooltip, Typography } from 'antd';

import { plainToolLabel, toolDisplay } from '../../utils/toolName';

export { plainToolLabel, registerToolNames, toolDisplay, toolLabel } from '../../utils/toolName';
export type { ToolDisplay } from '../../utils/toolName';

/** The tool name in a table cell: the readable name, with the exposed technical name in a tooltip. */
export function ToolNameText({ toolName, strong = false, plain = false }: { toolName?: string | null; strong?: boolean; plain?: boolean }) {
  const display = toolDisplay(toolName);
  if (!display.label) return <>—</>;
  const label = plain ? plainToolLabel(toolName) : display.label;
  // One line, cut with an ellipsis (never mid-glyph); the full name is the tooltip.
  const text = <Typography.Text strong={strong} className="approvals-tool-name">{label}</Typography.Text>;
  return (
    <Tooltip title={display.isFriendly ? <>{label}. Exposed to models as <code>{display.technical}</code></> : label}>
      {text}
    </Tooltip>
  );
}
