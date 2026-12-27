import { useId, useState } from 'react';
import { Button, Tag } from 'antd';
import { DownOutlined, LockOutlined, RightOutlined } from '@ant-design/icons';
import { LariBadgeCount } from '../../design-system/components/LariBadgeCount';
import { AgentNameList } from './AgentNameList';
import { delegationSentence, type AgentEditorSummaryModel } from './agentEditorModel';
import './agentEditor.css';
import { t } from '../../i18n';

type Panel = 'targets' | 'parents' | 'help';

/**
 * The note at the top of the agent editor, as one line: where the agent comes from, its place in the hierarchy and how many
 * agents it delegates to. The names behind the count open on demand in a searchable list, and the explanation of what a
 * host-defined agent means is one click away instead of a paragraph above the form.
 */
export function AgentEditorSummary({ model }: { model: AgentEditorSummaryModel }) {
  const [open, setOpen] = useState<Record<Panel, boolean>>({ targets: false, parents: false, help: false });
  const baseId = useId();
  const toggle = (panel: Panel) => setOpen((current) => ({ ...current, [panel]: !current[panel] }));
  const meta = [
    model.roleLabel && model.roleLabel !== model.heading ? model.roleLabel : '',
    model.routeText,
    delegationSentence(model.targets.length),
  ].filter(Boolean);

  const disclosure = (panel: Panel, label: string, count?: number) => (
    <Button
      type="link"
      size="small"
      className="agent-editor__summary-toggle"
      aria-expanded={open[panel]}
      aria-controls={`${baseId}-${panel}`}
      icon={open[panel] ? <DownOutlined aria-hidden="true" /> : <RightOutlined aria-hidden="true" />}
      onClick={() => toggle(panel)}
    >
      {label}
      {count !== undefined && <LariBadgeCount count={count} />}
    </Button>
  );

  return (
    <section
      className={`agent-editor__summary agent-editor__summary--${model.origin}`}
      aria-label={t('About this agent')}
    >
      <p className="agent-editor__summary-line">
        {model.origin === 'host' && <LockOutlined className="agent-editor__summary-icon" aria-hidden="true" />}
        <strong className="agent-editor__summary-lead">{model.heading}</strong>
        {model.customized && <>{t(', customized for this organization')}</>}
        {meta.map((part) => <span key={part}>{' · '}{part}</span>)}
      </p>
      <div className="agent-editor__summary-actions">
        {model.targets.length > 0 && disclosure('targets', t('Show delegation targets'), model.targets.length)}
        {model.parents.length > 0 && disclosure('parents', t('Show delegated by'), model.parents.length)}
        {model.help.length > 0 && disclosure('help', t('What does this mean?'))}
      </div>
      {open.targets && model.targets.length > 0 && (
        <div id={`${baseId}-targets`} className="agent-editor__summary-panel">
          <AgentNameList items={model.targets} noun={t('delegation targets')} initiallyExpanded />
        </div>
      )}
      {open.parents && model.parents.length > 0 && (
        <div id={`${baseId}-parents`} className="agent-editor__summary-panel">
          <AgentNameList items={model.parents} noun={t('delegating agents')} initiallyExpanded />
        </div>
      )}
      {open.help && model.help.length > 0 && (
        <ul id={`${baseId}-help`} className="agent-editor__summary-panel agent-editor__summary-help">
          {model.help.map((line) => <li key={line}>{line}</li>)}
        </ul>
      )}
    </section>
  );
}

/** "from server" marker of a field the host owns (the name of a host-defined agent): a lock and a tag, not only a grey box. */
export function FromHostTag() {
  return (
    <Tag className="agent-editor__host-tag" icon={<LockOutlined aria-hidden="true" />}>
      {t('from server')}
    </Tag>
  );
}
