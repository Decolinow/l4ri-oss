import { LariIdCell } from '../../design-system/components/LariIdCell';
import { msg, t } from '../../i18n';

const SEARCH_PLACEHOLDERS: Readonly<Record<string, string>> = {
  agents: msg('Search agents…'),
  skills: msg('Search skills…'),
  prompts: msg('Search prompts…'),
};

/**
 * What the Agents, Skills and Prompts lists share: the search box, the Enabled and Disabled filter and the order by name
 * the list opens with. Spread the result into the `LariDataTable`.
 */
export function catalogListHeader<T>({
  noun,
  searchText,
  isEnabled,
  nameColumn,
}: {
  /** Plural, lower case: it names the search box and the count ("skills"). */
  noun: string;
  searchText: (item: T) => string;
  isEnabled: (item: T) => boolean;
  /** The header of the column that holds the name. It needs a `sortValue`. */
  nameColumn: string;
}) {
  return {
    searchPlaceholder: SEARCH_PLACEHOLDERS[noun] ? t(SEARCH_PLACEHOLDERS[noun]) : `${t('Search {noun}', { noun })}…`,
    getSearchText: searchText,
    itemNoun: noun,
    chipFilter: {
      label: t('Status'),
      get: (item: T) => (isEnabled(item) ? 'enabled' : 'disabled'),
      options: [
        { value: 'enabled', label: t('Enabled') },
        { value: 'disabled', label: t('Disabled') },
      ],
    },
    defaultSort: { key: nameColumn, direction: 'ascend' as const },
    defaultChip: 'enabled',
  };
}

/**
 * A description as a list shows it: without the "Use when" that opens most of them, which would make the first line of
 * every row read alike.
 */
export function catalogDescription(description: string | null | undefined): string {
  // A product registers translations of the descriptions its server writes; any other text is shown as sent.
  // "Use quando for criar" keeps its sense as "Para criar"; cutting only "Use quando" would leave "For criar".
  const text = t(description ?? '').replace(/^\s*use quando for\s+/i, 'Para ').replace(/^\s*(use (this (skill|agent|prompt) )?(when|whenever)|use quando)\s+/i, '');
  return text.charAt(0).toUpperCase() + text.slice(1);
}

/** The identifier of a catalog row, shown with its copy button when the person opens the row's details. */
export function CatalogIdentifier({ label, value }: { label: string; value: string }) {
  return (
    <dl className="lari-dt-fields">
      <div className="lari-dt-fields__pair">
        <dt>{label}</dt>
        <dd><LariIdCell value={value} label={label.toLowerCase()} maxLength={64} /></dd>
      </div>
    </dl>
  );
}
