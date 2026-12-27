import type { ReactNode } from 'react';

/** What a host adds to the editor of a saved agent, such as links to the settings it keeps for that agent elsewhere. */
export type AgentEditorPanelRenderer = (agent: { id: string; name: string }) => ReactNode;

let renderer: AgentEditorPanelRenderer | null = null;

/** The host's panel in the agent editor. Call before rendering. */
export function registerAgentEditorPanel(render: AgentEditorPanelRenderer | null): void {
  renderer = render;
}

export function agentEditorPanel(agent: { id: string; name: string }): ReactNode {
  return renderer ? renderer(agent) : null;
}
