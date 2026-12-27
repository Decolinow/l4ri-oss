import type { ReactNode } from 'react';

/** What a host draws for a waiting call, so its media is seen before it is approved. */
export type ToolPreviewRenderer = (call: { toolName: string; arguments: Readonly<Record<string, unknown>> }) => ReactNode;

let renderer: ToolPreviewRenderer | null = null;

/** The host's preview of the picture or video a call names. It returns null for a call with nothing to show. Call before rendering. */
export function registerToolPreview(render: ToolPreviewRenderer | null): void {
  renderer = render;
}

export function toolPreview(toolName: string, args: unknown): ReactNode {
  if (!renderer || !args || typeof args !== 'object') return null;
  return renderer({ toolName, arguments: args as Readonly<Record<string, unknown>> });
}
