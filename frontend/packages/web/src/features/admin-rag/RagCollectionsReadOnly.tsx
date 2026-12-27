import React, { useEffect, useState } from 'react';
import { LariDataTable, LariEmptyState } from '../../design-system/components';
import { LariStatusTag } from '../../design-system/components/LariStatusTag';
import { LariPageSkeleton } from '../../design-system/components/LariPageSkeleton';
import { useApiRequest } from '../../hooks/useApiRequest';
import { AdminLoadFailure, useLoadFailure } from '../admin/loadFailure';
import { t } from '../../i18n';
import type { RagCollection } from '../../types';

/** The collections by name, for who may see them and not change them: no documents and no actions. */
export default function RagCollectionsReadOnly() {
  const requestJson = useApiRequest();
  const loadFailure = useLoadFailure();
  const [collections, setCollections] = useState<RagCollection[] | null>(null);

  useEffect(() => {
    (requestJson('/api/admin/rag/collections') as Promise<RagCollection[]>).then(setCollections).catch(loadFailure.fail);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [requestJson, loadFailure.attempt]);

  if (loadFailure.failure) {
    return <AdminLoadFailure error={loadFailure.failure.error} subject={t('Collections')} onRetry={loadFailure.retry} />;
  }
  if (!collections) return <LariPageSkeleton label={t('Loading collections')} rows={6} card />;

  return (
    <LariDataTable
      items={collections}
      getKey={(collection) => collection.id}
      getRowLabel={(collection) => collection.name}
      getSearchText={(collection) => `${collection.name} ${collection.description ?? ''}`}
      emptyState={<LariEmptyState description={t('No collections yet.')} />}
      columns={[
        { header: t('Name'), render: (collection) => collection.name },
        { header: t('Description'), render: (collection) => collection.description || t('No description') },
        { header: t('Status'), render: (collection) => <LariStatusTag status={collection.isEnabled ? 'Enabled' : 'Disabled'} /> },
      ]}
    />
  );
}
