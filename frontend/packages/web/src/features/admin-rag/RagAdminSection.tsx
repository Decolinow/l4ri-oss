import { t } from '../../i18n';
import type { ModuleStatus } from '../../types';
import React, { useCallback, useEffect, useState } from 'react';
import RagAdminPanel from './RagAdminPanel';
import RagCollectionsReadOnly from './RagCollectionsReadOnly';
import { useCanUse } from '../admin/useCanUse';
import RagPoliciesPanel from './RagPoliciesPanel';
import RagGraphTab, { type RagGraphSelection } from './RagGraphTab';
import RagGraphEntities from './RagGraphEntities';
import { Flex, Segmented } from 'antd';
import { LariTabs } from '../../design-system/components/LariTabs';
import { lariIcons } from '../../design-system/icons/lariIcons';
import { ragViewPath, readRagNavigation, type RagGraphMode, type RagNavigation, type RagView } from '../../pages/AdminPage/adminNavigation';

/**
 * RAG admin section (R6.1): hosts the collections workspace, the RAG policy templates panel and, when a graph storage module is
 * enabled, the Graph tab. The Graph tab has two modes: Documents inspects a collection's documents, chunks and embeddings, and
 * Entities is the tenant-wide entity explorer (search, neighbors, sources). The open tab, the mode and the selection live in the
 * address (`/admin/rag?view=policies`, `?view=graph&collection=&document=&chunk=`, `?view=graph&mode=entities&entity=`), so they
 * can be linked to and survive a reload; a parameter that is malformed or names a tab that is not available opens Collections.
 */
export default function RagAdminSection({
  modules,
  graphEnabled = false,
  onNotice,
  onError,
  onNavigatePath,
}: {
  modules?: ModuleStatus[];
  /** True when the `GraphStorage` module category is enabled (the condition of the Graph tab): shows the Graph tab. */
  graphEnabled?: boolean;
  onNotice: (message: string) => void;
  onError: (message: string | null) => void;
  /** Changes the address through the host's router; without it the section writes the address itself. */
  onNavigatePath?: (path: string) => void;
}) {
  const [navigation, setNavigation] = useState<RagNavigation>(readRagNavigation);
  // The collection the Collections tab had open, so the Graph tab opens on it.
  const [lastCollectionId, setLastCollectionId] = useState('');

  useEffect(() => {
    const onPopState = () => setNavigation(readRagNavigation());
    window.addEventListener('popstate', onPopState);
    return () => window.removeEventListener('popstate', onPopState);
  }, []);

  // Who only manages agents reads the collections and search rules an agent may use.
  const readOnly = !useCanUse()('lari.knowledge.manage');
  const showGraph = graphEnabled && !readOnly;

  const activeTab: RagView = navigation.view === 'graph' && !showGraph ? 'collections' : navigation.view;

  const go = useCallback((next: RagNavigation, replace = false) => {
    setNavigation(next);
    const path = ragViewPath(next.view, {
      collectionId: next.collectionId,
      documentId: next.documentId,
      chunkIndex: next.chunkIndex,
      graphMode: next.graphMode,
      entityId: next.entityId,
    });
    if (onNavigatePath) onNavigatePath(path);
    else if (replace) window.history.replaceState(null, '', path);
    else window.history.pushState(null, '', path);
  }, [onNavigatePath]);

  const handleSelection = useCallback((selection: RagGraphSelection, options?: { replace?: boolean }) => {
    setLastCollectionId(selection.collectionId);
    go({ view: 'graph', graphMode: 'documents', entityId: '', ...selection }, options?.replace === true);
  }, [go]);

  const handleEntity = useCallback((entityId: string) => {
    go({ view: 'graph', graphMode: 'entities', collectionId: '', documentId: '', chunkIndex: null, entityId });
  }, [go]);

  const handleMode = useCallback((mode: RagGraphMode) => {
    if (mode === 'entities') handleEntity('');
    else go({ view: 'graph', graphMode: 'documents', collectionId: '', documentId: '', chunkIndex: null, entityId: '' });
  }, [go, handleEntity]);

  /** A source chunk of an entity opens in the Documents mode, on that chunk. */
  const handleOpenDocument = useCallback((collectionId: string, documentId: string, chunkIndex?: number) => {
    go({ view: 'graph', graphMode: 'documents', collectionId, documentId, chunkIndex: chunkIndex ?? null, entityId: '' });
  }, [go]);

  const tabs = [
    { id: 'collections', label: t('Collections'), icon: <lariIcons.knowledge aria-hidden /> },
    { id: 'policies', label: t('Search rules'), icon: <lariIcons.policy aria-hidden /> },
    ...(showGraph ? [{ id: 'graph', label: t('Graph'), icon: <lariIcons.graph aria-hidden /> }] : []),
  ];

  return (
    <Flex vertical gap="middle">
      <LariTabs
        ariaLabel={t('RAG views')}
        activeId={activeTab}
        onChange={(id) => go({ view: id as RagView, graphMode: 'documents', collectionId: '', documentId: '', chunkIndex: null, entityId: '' })}
        tabs={tabs}
      />
      {activeTab === 'collections' && readOnly ? (
        <RagCollectionsReadOnly />
      ) : activeTab === 'collections' ? (
        <RagAdminPanel modules={modules} onNotice={onNotice} onError={onError} onSelectedCollectionChange={setLastCollectionId} />
      ) : activeTab === 'policies' ? (
        <RagPoliciesPanel readOnly={readOnly} modules={modules} onNotice={onNotice} onError={onError} />
      ) : (
        <Flex vertical gap="middle">
          <Segmented<RagGraphMode>
            value={navigation.graphMode}
            onChange={handleMode}
            aria-label={t('Graph view')}
            options={[{ value: 'documents', label: t('Documents') }, { value: 'entities', label: t('Entities') }]}
          />
          {navigation.graphMode === 'entities' ? (
            <RagGraphEntities
              entityId={navigation.entityId}
              onSelectEntity={handleEntity}
              onOpenRagDocument={handleOpenDocument}
              onError={onError}
            />
          ) : (
            <RagGraphTab
              selection={{ collectionId: navigation.collectionId, documentId: navigation.documentId, chunkIndex: navigation.chunkIndex }}
              defaultCollectionId={lastCollectionId}
              onSelectionChange={handleSelection}
              onOpenGraphEntity={handleEntity}
              onError={onError}
            />
          )}
        </Flex>
      )}
    </Flex>
  );
}
