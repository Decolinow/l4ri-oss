import { lariIcons } from '../../design-system/icons/lariIcons';

/**
 * The registry icons of this area, hidden from assistive technology: the text beside each one already names it, and an
 * icon's own label ("robot", "apartment") would otherwise become part of the name of the tab or heading that holds it.
 */
export function AgentGlyph() {
  const Icon = lariIcons.agent;
  return <span aria-hidden="true" className="agent-glyph"><Icon aria-hidden /></span>;
}

/** The topology glyph: the agent tree and the tab that opens it, nothing else. */
export function TopologyGlyph() {
  const Icon = lariIcons.topology;
  return <span aria-hidden="true" className="agent-glyph"><Icon aria-hidden /></span>;
}
