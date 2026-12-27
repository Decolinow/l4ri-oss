import { useEffect, useState } from 'react';
import { useApiRequest } from '../../hooks/useApiRequest';
import type { RagCollection, RagSearchSettings } from '../../types';

/** The settings a collection's searches run with now, or null when the server does not say. */
export async function loadSearchSettings(
  requestJson: ReturnType<typeof useApiRequest>,
  collectionId: string,
): Promise<RagSearchSettings | null> {
  try {
    const settings = await requestJson(`/api/admin/rag/collections/${collectionId}/search-settings/effective`) as RagSearchSettings;
    return settings?.hybridSearch ? settings : null;
  } catch {
    return null;
  }
}

/** Whether this server can write hypothetical answers, read through any collection. Undefined while unknown. */
export function useHydeAvailable(active: boolean): boolean | undefined {
  const requestJson = useApiRequest();
  const [available, setAvailable] = useState<boolean | undefined>(undefined);
  useEffect(() => {
    if (!active) return undefined;
    let current = true;
    const load = async () => {
      const collections = await (requestJson('/api/admin/rag/collections') as Promise<RagCollection[]>).catch(() => []);
      const first = Array.isArray(collections) ? collections[0] : undefined;
      const settings = first ? await loadSearchSettings(requestJson, first.id) : null;
      if (current && settings) setAvailable(settings.hyDEAvailable);
    };
    void load();
    return () => { current = false; };
  }, [active, requestJson]);
  return available;
}
