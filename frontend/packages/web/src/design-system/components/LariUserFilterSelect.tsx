import { KeyboardEvent, useMemo, useState } from 'react';
import { Input, Select } from 'antd';
import { t } from '../../i18n';

/** The few user fields the filter shows; a full access profile satisfies it. */
export interface LariUserFilterOption {
  userId: string;
  displayName?: string | null;
  userName?: string | null;
  email?: string | null;
}

export interface LariUserFilterSelectProps {
  /** The selected user id; empty means every user. */
  value: string;
  /** Called with the new id as the user picks, clears or (without a user list) types. */
  onChange: (value: string) => void;
  /** Called when a choice is final: a pick from the list, a clear, or Enter and blur in the text fallback. */
  onCommit: (value: string) => void;
  /** The users to choose from. Without a list the control is a plain text field for the id. */
  users?: LariUserFilterOption[];
  onKeyDown?: (event: KeyboardEvent<HTMLInputElement>) => void;
  /** What an empty choice means here ("Your own memories"); the default is "All users" ("User ID" for the text field). */
  placeholder?: string;
  'aria-label'?: string;
}

function userLabel(user: LariUserFilterOption): string {
  const name = user.displayName || user.userName || user.userId;
  const detail = user.email || user.userName;
  return detail && detail !== name ? `${name} (${detail})` : name;
}

/**
 * A searchable choice of users for an audit filter. Search matches the display name, user name, e-mail and id. A user id
 * that is not in the list (a deleted account, an id copied from a log) can still be used: typing it offers it as a choice.
 * Without a user list the control degrades to a text field that applies on Enter and on blur.
 */
export function LariUserFilterSelect({
  value,
  onChange,
  onCommit,
  users,
  onKeyDown,
  placeholder,
  'aria-label': ariaLabel = t('Filter by user (optional)'),
}: LariUserFilterSelectProps) {
  const [search, setSearch] = useState('');

  const options = useMemo(() => {
    const items = (users ?? []).map((user) => ({
      value: user.userId,
      label: userLabel(user),
      searchText: `${user.displayName ?? ''} ${user.userName ?? ''} ${user.email ?? ''} ${user.userId}`.toLowerCase(),
    }));
    const known = (id: string) => items.some((item) => item.value === id);
    const extras: typeof items = [];
    const typed = search.trim();
    if (typed && !known(typed)) {
      extras.push({ value: typed, label: t('Use the id "{id}"', { id: typed }), searchText: typed.toLowerCase() });
    }
    if (value && !known(value) && value !== typed) {
      extras.push({ value, label: value, searchText: value.toLowerCase() });
    }
    // The typed id goes last, so Enter on a search that matches a user picks the user, not the literal text.
    return [...items, ...extras];
  }, [search, users, value]);

  if (!users || users.length === 0) {
    return (
      <Input
        aria-label={ariaLabel}
        value={value}
        onChange={(event) => onChange(event.target.value)}
        onBlur={() => onCommit(value)}
        onKeyDown={onKeyDown}
        placeholder={placeholder ?? t('User ID')}
      />
    );
  }

  return (
    <Select
      aria-label={ariaLabel}
      showSearch
      allowClear
      virtual={false}
      className="lari-u-width-100-percent"
      placeholder={placeholder ?? t('All users')}
      value={value || undefined}
      options={options}
      filterOption={(input, option) => {
        const needle = input.trim().toLowerCase();
        return !needle || (option as { searchText?: string } | undefined)?.searchText?.includes(needle) === true;
      }}
      onSearch={setSearch}
      onChange={(next) => {
        const id = typeof next === 'string' ? next : '';
        setSearch('');
        onChange(id);
        onCommit(id);
      }}
      onOpenChange={(open) => { if (!open) setSearch(''); }}
    />
  );
}
