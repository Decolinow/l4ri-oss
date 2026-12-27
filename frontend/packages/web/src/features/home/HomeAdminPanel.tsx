import React, { useEffect, useState } from 'react';
import { LariTabs } from '../../design-system/components/LariTabs';
import { t } from '../../i18n';
import ConnectionTab from './ConnectionTab';
import EntitiesTab from './EntitiesTab';
import HistoryTab from './HistoryTab';
import LimitsTab from './LimitsTab';
import { homePeople } from './homePeople';
import './home.css';

export interface HomeTabProps {
  onNotice: (message: string) => void;
  onError: (message: string | null) => void;
}

/** The home of the organization: connection, who may use what, limits and history. */
export default function HomeAdminPanel({ onTabLabel, ...props }: HomeTabProps & {
  /** Told the name of the open tab, for the trail of the page. */
  onTabLabel?: (label: string) => void;
}) {
  // A link may name the tab, as the answer of the chat does.
  const [tab, setTab] = useState(() => new URLSearchParams(window.location.search).get('tab') || 'connection');
  const people = homePeople();
  const names: Readonly<Record<string, string>> = {
    connection: t('Connection'), people: t('People'), entities: t('Devices'), limits: t('Limits'), history: t('History'),
  };
  const tabName = names[tab] ?? names.connection;
  useEffect(() => onTabLabel?.(tabName), [onTabLabel, tabName]);
  return (
    <div className="casa">
      <LariTabs
        ariaLabel={t('Smart home sections')}
        activeId={tab}
        onChange={setTab}
        tabs={[
          { id: 'connection', label: names.connection, children: <ConnectionTab {...props} /> },
          ...(people ? [{ id: 'people', label: names.people, children: <>{people.render()}</> }] : []),
          {
            id: 'entities',
            label: names.entities,
            children: <EntitiesTab {...props} onOpenConnection={() => setTab('connection')} onOpenPeople={people ? () => setTab('people') : undefined} />,
          },
          { id: 'limits', label: names.limits, children: <LimitsTab {...props} /> },
          { id: 'history', label: names.history, children: <HistoryTab /> },
        ]}
      />
    </div>
  );
}
