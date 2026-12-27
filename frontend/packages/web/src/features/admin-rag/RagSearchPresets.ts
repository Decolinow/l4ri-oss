import { msg } from '../../i18n';
import { HybridSearchConfig, defaultHybridSearchConfig } from '../../types';

/** The three ways a search rule is chosen on the screen. */
export type RagSearchChoice = 'meaning' | 'meaning-and-words' | 'custom';

export const searchPresets: Record<Exclude<RagSearchChoice, 'custom'>, HybridSearchConfig> = {
  meaning: defaultHybridSearchConfig,
  'meaning-and-words': { ...defaultHybridSearchConfig, keywordEnabled: true },
};

export const searchChoices: readonly { value: RagSearchChoice; label: string; help: string }[] = [
  { value: 'meaning', label: msg('By meaning only'), help: msg('Finds passages that say the same thing, even in other words.') },
  { value: 'meaning-and-words', label: msg('Meaning and exact words'), help: msg('Good for codes and names that must match letter by letter.') },
  { value: 'custom', label: msg('Custom'), help: msg('Choose every detail under Advanced.') },
];

/** What the server uses for a field a configuration leaves out. */
const serverDefaults: Partial<HybridSearchConfig> = {
  minScore: null,
  rerankModelId: null,
  graphRescoreWeight: 0.25,
  candidatePoolSize: null,
  hyDEEnabled: false,
  hyDECount: 3,
  hyDEAnswersAsDocuments: false,
  graphTimeoutMilliseconds: 1500,
  keywordDropStopWords: false,
  lexicalIncludesContent: false,
  rerankTimeoutMilliseconds: null,
  rerankCandidateLimit: null,
  rerankBoundedOutput: false,
  rerankLanguageNeutralPrompt: false,
  compactPassages: false,
};

/** The simple choice a stored configuration is exactly equal to; anything else is custom, and keeps all its fields. */
export function searchChoiceOf(config: HybridSearchConfig): RagSearchChoice {
  const filled = (value: HybridSearchConfig): Record<string, unknown> => ({
    ...serverDefaults,
    ...Object.fromEntries(Object.entries(value).filter(([, field]) => field !== null && field !== undefined)),
  });
  const actual = filled(config);
  const same = (preset: HybridSearchConfig) => {
    const expected = filled(preset);
    return Object.keys({ ...actual, ...expected }).every((key) => (actual[key] ?? null) === (expected[key] ?? null));
  };
  if (same(searchPresets.meaning)) return 'meaning';
  return same(searchPresets['meaning-and-words']) ? 'meaning-and-words' : 'custom';
}

/** A short name of what a configuration does, for a sentence or a list. */
export function searchChoiceName(config: HybridSearchConfig): string {
  const choice = searchChoiceOf(config);
  if (choice === 'meaning') return msg('By meaning');
  return choice === 'meaning-and-words' ? msg('Meaning and exact words') : msg('Custom');
}
