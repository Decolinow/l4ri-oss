import React from 'react';
import { Tooltip, Typography } from 'antd';

/**
 * Tools an administrator registers in Integrations are exposed to models under a technical name: `api_` or `mcp_`, the tool name and
 * a 12-character id suffix (MCP tools add `_` and an 8-character hash), for example `api_issue_refund_01a2144487f9`. This returns
 * the readable name a person recognises ("Issue refund"); a name that is not of that shape (a built-in tool such as `generate_guid`)
 * is returned unchanged. The technical name stays available as `technical`.
 */
export interface ToolDisplay {
  /** What the screen shows. */
  label: string;
  /** The exposed name the model and the run trace use. */
  technical: string;
  /** True when `label` differs from `technical`. */
  isFriendly: boolean;
}

const EXPOSED_NAME = /^(?:api|mcp)_(.+?)_[0-9a-f]{12}(?:_[0-9a-f]{8})?$/i;

export function toolDisplay(toolName: string | null | undefined): ToolDisplay {
  const technical = toolName ?? '';
  const match = EXPOSED_NAME.exec(technical);
  if (!match) return { label: technical, technical, isFriendly: false };
  const words = match[1].replace(/[_\s]+/g, ' ').trim();
  const label = words ? words.charAt(0).toUpperCase() + words.slice(1) : technical;
  return { label, technical, isFriendly: label !== technical };
}

/** The readable name of a tool as plain text (for sentences, dialog titles and accessible names). */
export function toolLabel(toolName: string | null | undefined): string {
  return toolDisplay(toolName).label;
}

/** The tool name in a table cell: the readable name, with the exposed technical name in a tooltip. */
export function ToolNameText({ toolName, strong = false }: { toolName?: string | null; strong?: boolean }) {
  const display = toolDisplay(toolName);
  if (!display.label) return <>—</>;
  // One line, cut with an ellipsis (never mid-glyph); the full name is the tooltip.
  const text = <Typography.Text strong={strong} className="approvals-tool-name">{display.label}</Typography.Text>;
  return (
    <Tooltip title={display.isFriendly ? <>{display.label}. Exposed to models as <code>{display.technical}</code></> : display.label}>
      {text}
    </Tooltip>
  );
}
