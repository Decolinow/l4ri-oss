import { useId, useMemo, useState } from 'react';
import { Button, Tag } from 'antd';
import { SearchOutlined } from '@ant-design/icons';
import { LariFormInput } from '../../design-system/components/LariForm';
import './agentEditor.css';
import { t } from '../../i18n';

/**
 * A list of names (delegation targets, tools, tags) that can be long. It shows the first few as chips and "+N more";
 * the rest opens into a searchable list capped in height, so a host with sixty agents never turns a dialog into a wall of text.
 */
export function AgentNameList({
  items,
  noun,
  previewCount = 8,
  initiallyExpanded = false,
  emptyLabel = t('None'),
  className,
}: {
  items: string[];
  /** What the names are, in the plural ("delegation targets"): used in the search label and the empty search result. */
  noun: string;
  /** How many chips show before "+N more". */
  previewCount?: number;
  /** Open the full list at once (the disclosure that already asked for it). */
  initiallyExpanded?: boolean;
  emptyLabel?: string;
  className?: string;
}) {
  const [expanded, setExpanded] = useState(initiallyExpanded);
  const [query, setQuery] = useState('');
  const regionId = useId();
  const needle = query.trim().toLowerCase();
  const visible = useMemo(
    () => (needle ? items.filter((item) => item.toLowerCase().includes(needle)) : items),
    [items, needle]
  );
  const classes = ['agent-name-list', className].filter(Boolean).join(' ');

  if (items.length === 0) {
    return <span className={`${classes} agent-name-list--empty`}>{emptyLabel}</span>;
  }

  const overflow = items.length - previewCount;
  if (!expanded && overflow <= 0) {
    return (
      <ul className={`${classes} agent-name-list__chips`} aria-label={noun}>
        {items.map((item) => <li key={item}><Tag title={item}>{item}</Tag></li>)}
      </ul>
    );
  }

  if (!expanded) {
    return (
      <div className={classes}>
        <ul className="agent-name-list__chips" aria-label={noun}>
          {items.slice(0, previewCount).map((item) => <li key={item}><Tag title={item}>{item}</Tag></li>)}
          <li>
            <Button
              size="small"
              type="link"
              className="agent-name-list__more"
              aria-expanded={false}
              aria-controls={regionId}
              onClick={() => setExpanded(true)}
            >
              {t('+{total} more', { total: overflow })}
            </Button>
          </li>
        </ul>
      </div>
    );
  }

  return (
    <div className={classes} id={regionId}>
      <div className="agent-name-list__tools">
        {items.length > previewCount && (
          <LariFormInput
            className="agent-name-list__search"
            aria-label={t('Search {noun}', { noun })}
            placeholder={t('Search {total} {noun}', { total: items.length, noun })}
            prefix={<SearchOutlined aria-hidden="true" />}
            allowClear
            value={query}
            onChange={(event) => setQuery(event.target.value)}
          />
        )}
        <span className="agent-name-list__count" role="status">
          {needle
            ? t('{shown} of {total}', { shown: visible.length, total: items.length })
            : t('{total} {noun}', { total: items.length, noun })}
        </span>
        {items.length > previewCount && !initiallyExpanded && (
          <Button size="small" type="link" aria-expanded onClick={() => { setExpanded(false); setQuery(''); }}>
            {t('Show fewer')}
          </Button>
        )}
      </div>
      {visible.length === 0 ? (
        <p className="agent-name-list__none">{t('No {noun} match “{query}”.', { noun, query: query.trim() })}</p>
      ) : (
        <ul className="agent-name-list__chips agent-name-list__scroll" aria-label={noun} tabIndex={0}>
          {visible.map((item) => <li key={item}><Tag title={item}>{item}</Tag></li>)}
        </ul>
      )}
    </div>
  );
}
