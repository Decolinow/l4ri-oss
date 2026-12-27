import { useEffect, useRef } from 'react';
import { Button } from 'antd';
import {
  LariFormField as FormField,
  LariFormGrid as FormGrid,
} from '../../design-system/components/LariForm';
import { LariFormSelect as FormSelect } from '../../design-system/components';
import type { AdminAgent } from '../../types';
import { msg, t } from '../../i18n';

/** The steps of the New agent dialog. An existing agent is edited on one page with a section list instead. */
export const NEW_AGENT_STEPS = [msg('Basics'), msg('Tools and skills'), msg('Advanced')] as const;

/**
 * The step list of the New agent dialog, in the place of the section list. Any step can be opened at any time: the footer
 * says what is still missing, so nobody has to walk through the advanced settings to save.
 */
export function NewAgentStepNav({ step, onStep }: { step: number; onStep: (step: number) => void }) {
  const navRef = useRef<HTMLElement | null>(null);
  const previous = useRef(step);

  // A new step starts at its top, and the focus follows it: the button that moved there may no longer exist.
  useEffect(() => {
    if (previous.current === step) return;
    previous.current = step;
    const body = navRef.current?.closest<HTMLElement>('.agent-editor__body');
    if (body) body.scrollTop = 0;
    navRef.current?.querySelector<HTMLElement>('[aria-current="step"]')?.focus({ preventScroll: true });
  }, [step]);

  return (
    <nav ref={navRef} className="agent-editor__nav" aria-label={t('Steps')}>
      <ul>
        {NEW_AGENT_STEPS.map((label, index) => (
          <li key={label}>
            <Button
              type="text"
              className={`agent-editor__nav-item${index === step ? ' agent-editor__nav-item--active' : ''}`}
              aria-current={index === step ? 'step' : undefined}
              onClick={() => onStep(index)}
            >
              {index + 1}. {t(label)}
            </Button>
          </li>
        ))}
      </ul>
    </nav>
  );
}

/** The first choice of a new agent: a blank one, or a copy of an agent that already exists. */
export function TemplateAgentField({
  agents,
  value,
  onChange,
}: {
  agents: AdminAgent[];
  /** The id of the agent the draft was copied from; empty for a blank agent. */
  value: string;
  onChange: (agentId: string) => void;
}) {
  if (agents.length === 0) return null;
  return (
    <div className="agent-editor__template">
      <FormGrid columns={1}>
        <FormField
          label={t('Start from an existing agent')}
          hint={t('Copies its instructions, model, tools and other settings. You still choose the name.')}
        >
          <FormSelect
            aria-label={t('Start from an existing agent')}
            showSearch
            optionFilterProp="label"
            value={value}
            onChange={(event) => onChange(event.target.value)}
          >
            <option value="">{t('Blank agent')}</option>
            {agents.map((agent) => (
              <option key={agent.id} value={agent.id}>{agent.name}</option>
            ))}
          </FormSelect>
        </FormField>
      </FormGrid>
    </div>
  );
}
