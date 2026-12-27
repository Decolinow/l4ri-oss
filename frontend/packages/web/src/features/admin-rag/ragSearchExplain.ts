import { msg, t } from '../../i18n';
import type { RagSearchSettings, RagSearchSourceName } from '../../types';

export type RagResultStrength = 'strong' | 'medium' | 'weak';

/** Strength by position in the list: scores of different fusions cannot be compared, positions can. */
export function resultStrength(index: number, count: number): RagResultStrength {
  if (index < Math.ceil(count / 3)) return 'strong';
  return index < Math.ceil((count * 2) / 3) ? 'medium' : 'weak';
}

export const strengthLabels: Record<RagResultStrength, string> = {
  strong: msg('Strong'),
  medium: msg('Medium'),
  weak: msg('Weak'),
};

export const sourceLabels: Record<RagSearchSourceName, string> = {
  vector: msg('By meaning'),
  keyword: msg('By exact word'),
  graph: msg('Through the graph'),
};

/** A stage that failed, in words. `stage:reason` as the server reports it. */
export function degradationText(degradation: string): string {
  const [stage, reason] = degradation.split(':');
  if (stage === 'hyde') {
    if (reason === 'unavailable') return t('This server cannot write a hypothetical answer, so the question was searched as typed.');
    return t('The hypothetical answer did not work, so the question was searched as typed.');
  }
  if (stage === 'reranker') return t('Reordering did not run; showing the original order.');
  if (stage === 'vector') return t('Searching by meaning did not work this time.');
  if (stage === 'keyword') return t('Searching by exact word did not work this time.');
  if (stage === 'graph') return t('Searching through the graph did not work this time.');
  return t('A search step did not run: {step}.', { step: degradation });
}

export function usedSources(settings: RagSearchSettings): string {
  const config = settings.hybridSearch;
  return [
    config.vectorEnabled && t('By meaning'),
    config.keywordEnabled && t('By exact word'),
    config.graphEnabled && t('Through the graph'),
  ].filter(Boolean).join(' + ');
}

/** The sentence above the results: whose settings ran and what they do. */
export function settingsSentence(settings: RagSearchSettings, agentName?: string): string {
  const values = { modes: usedSources(settings), max: settings.hybridSearch.maxResults, rule: settings.policyName ?? '', agent: agentName ?? '' };
  if (settings.origin === 'agent') return t('Using the rules of the agent {agent}: {modes}, up to {max} results.', values);
  if (settings.origin === 'collection') return t("Using this collection's own settings: {modes}, up to {max} results.", values);
  if (settings.origin === 'tenant-default') return t('Using the organization default "{rule}": {modes}, up to {max} results.', values);
  return t('Using the standard settings: {modes}, up to {max} results.', values);
}

/** HyDE is asked for and the server cannot do it. */
export const isHydeIgnored = (settings: RagSearchSettings) =>
  settings.hybridSearch.hyDEEnabled === true && !settings.hyDEAvailable;
