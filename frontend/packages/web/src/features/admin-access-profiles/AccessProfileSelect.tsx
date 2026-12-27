import React, { useMemo } from 'react';
import { LariMultiSelect } from '../../design-system/components/LariMultiSelect';
import type { LariMultiSelectOption } from '../../design-system/components/LariMultiSelect';
import type { AccessProfile, AccessProfileRef } from '../../types';
import { t } from '../../i18n';

/** The ids of the four profiles that live in code, the same in every tenant. */
export const BUILT_IN_PROFILE_IDS = ['administrator', 'developer', 'operator', 'viewer'] as const;
export const ADMINISTRATOR_PROFILE_ID = 'administrator';

export interface AccessProfileSelectProps {
  /** The profiles to offer: every one the caller can see. */
  profiles: readonly (AccessProfile | AccessProfileRef)[];
  /** Selected profile ids. */
  value: string[];
  onChange: (ids: string[]) => void;
  /** Names for selected ids the list does not hold (a profile of the target tenant, a deleted one). */
  knownRefs?: readonly AccessProfileRef[];
  /** Ids that are not offered (the registration defaults never offer `administrator`). */
  excludeIds?: readonly string[];
  /** The most profiles a person can hold; once reached, the others are disabled. */
  maxSelected?: number;
  disabled?: boolean;
  placeholder?: string;
  'aria-label': string;
  id?: string;
}

/** A built-in profile reads "Developer (built-in)" so the two kinds are told apart in the list and in the selected tags. */
export function profileOptionLabel(profile: Pick<AccessProfileRef, 'name' | 'builtIn'>): string {
  return profile.builtIn ? t('{name} (built-in)', { name: t(profile.name) }) : t(profile.name);
}

/**
 * One multi-select of access profiles by name, storing ids. Used by the Users editor, the registration defaults, the tenant
 * access dialog and the agent editor, so a profile is named the same way everywhere.
 */
export function AccessProfileSelect({
  profiles,
  value,
  onChange,
  knownRefs = [],
  excludeIds = [],
  maxSelected,
  disabled,
  placeholder = t('Select access profiles'),
  'aria-label': ariaLabel,
  id,
}: AccessProfileSelectProps) {
  const options = useMemo<LariMultiSelectOption[]>(() => {
    const excluded = new Set(excludeIds.map((item) => item.toLowerCase()));
    const byId = new Map<string, Pick<AccessProfileRef, 'name' | 'builtIn'>>();
    for (const ref of knownRefs) byId.set(ref.id, ref);
    for (const profile of profiles) byId.set(profile.id, profile);
    // A selected id the list lacks stays visible (with its name when known) so it can be removed.
    for (const selected of value) if (!byId.has(selected)) byId.set(selected, { name: selected, builtIn: false });
    const full = maxSelected !== undefined && value.length >= maxSelected;
    return Array.from(byId.entries())
      .filter(([profileId]) => !excluded.has(profileId.toLowerCase()) || value.includes(profileId))
      .map(([profileId, profile]) => ({
        value: profileId,
        label: profileOptionLabel(profile),
        searchText: `${profile.name} ${profileId}`,
        disabled: full && !value.includes(profileId),
      }));
  }, [excludeIds, knownRefs, maxSelected, profiles, value]);

  return (
    <LariMultiSelect
      id={id}
      aria-label={ariaLabel}
      placeholder={placeholder}
      options={options}
      value={value}
      disabled={disabled}
      onChange={onChange}
    />
  );
}
