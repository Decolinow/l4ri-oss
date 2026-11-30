import { useMemo } from 'react';
import type { LariNavigationTrailItem } from './frontendContracts';
import { useFrontendHost } from './frontendHostContext';

const NO_TRAIL: readonly LariNavigationTrailItem[] = [];

/**
 * Labels leading to the active route (`[group, section?, item]`) from the host's navigation
 * registry, shaped for `LariPageHeader`'s `breadcrumb`. On a detail route the last item is the
 * parent navigation entry with its `path`; append the current page's own label after it.
 */
export function useNavigationTrail(): readonly LariNavigationTrailItem[] {
  const { context, path, registry } = useFrontendHost();
  return useMemo(() => (registry ? registry.getNavigationTrail(path, context) : NO_TRAIL), [context, path, registry]);
}
