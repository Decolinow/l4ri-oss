import React, { useEffect, useState } from 'react';
import { ArrowDown } from 'lucide-react';
import { decisionElementId, goToDecision } from './pendingDecisions';
import { tn } from '../../i18n';
import './decision.css';

/** Above the message box, while every decision card is off the screen: how many wait, and the way to the first one. */
export function PendingDecisionChip({ toolIds }: { toolIds: readonly string[] }) {
  const [away, setAway] = useState<string[]>([]);
  const key = toolIds.join('|');

  useEffect(() => {
    setAway([]);
    if (!key || typeof IntersectionObserver !== 'function') return undefined;
    const visible = new Map<string, boolean>();
    const ids = key.split('|');
    const observer = new IntersectionObserver((entries) => {
      entries.forEach((entry) => visible.set(entry.target.id, entry.isIntersecting));
      const known = ids.filter((id) => visible.has(decisionElementId(id)));
      setAway(known.some((id) => visible.get(decisionElementId(id))) ? [] : known);
    });
    ids.forEach((id) => {
      const card = document.getElementById(decisionElementId(id));
      if (card) observer.observe(card);
    });
    return () => observer.disconnect();
  }, [key]);

  if (away.length === 0) return null;
  return (
    <button type="button" className="decision-chip" onClick={() => goToDecision(away[0])}>
      <span>{tn(away.length, '{count} decision waiting for you', '{count} decisions waiting for you')}</span>
      <ArrowDown size={14} aria-hidden />
    </button>
  );
}
