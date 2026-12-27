import React, { useId, useMemo, useState } from 'react';
import { Checkbox, Input, Tag, Typography } from 'antd';
import { SearchOutlined } from '@ant-design/icons';
import { LariAlert } from '../../design-system/components/LariAlert';
import type { PermissionCatalogEntry, PermissionCatalogue } from '../../types';
import {
  areaSelectionState,
  catalogueDescription,
  indexCatalogue,
  matchesPermissionQuery,
  orderedAreas,
  setPermissions,
  sourceTag,
  unknownPermissionIds,
} from './accessCatalog';
import { permissionLabel } from '../admin/accessControl';
import './accessProfiles.css';
import { msg, t, tn } from '../../i18n';

export const CANNOT_GRANT_REASON = msg('You do not hold this permission.');
export const RESTRICTED_GRANT_REASON = msg('Only someone who holds this permission can grant it, even an Administrator.');

/** The sentence shown next to a permission the caller cannot grant: the restricted one says that holding it is the only way. */
export function grantReasonText(entry: PermissionCatalogEntry): string {
  return t(entry.grantReason === 'restricted_grant' || (entry.restrictedGrant === true && !entry.grantReason)
    ? RESTRICTED_GRANT_REASON
    : CANNOT_GRANT_REASON);
}

export interface PermissionChecklistProps {
  catalogue: PermissionCatalogue;
  /** The permission ids of the profile being edited. Ids the catalogue lacks stay in the list and are shown as unknown. */
  value: string[];
  onChange: (permissions: string[]) => void;
  /** Every control is disabled (a built-in profile, or one stronger than the caller). */
  readOnly?: boolean;
}

const key = (id: string) => id.trim().toLowerCase();

/**
 * The permission checklist of the profile editor: a search field with a live count, then one fieldset per area of the
 * catalogue with a tri-state "Select all" and one checkbox per permission (label, one-line description, a tag for a tool or a
 * module). A permission the caller cannot grant is disabled and says why in text; host-level ones are not offered, a note
 * says they are granted to people.
 */
export function PermissionChecklist({ catalogue, value, onChange, readOnly = false }: PermissionChecklistProps) {
  const [query, setQuery] = useState('');
  const searchId = useId();
  const index = useMemo(() => indexCatalogue(catalogue), [catalogue]);
  const areas = useMemo(() => orderedAreas(catalogue), [catalogue]);
  const selected = useMemo(() => new Set(value.map(key)), [value]);
  const total = areas.reduce((sum, area) => sum + area.permissions.length, 0);
  const visibleAreas = useMemo(
    () => areas
      .map((area) => ({ area, entries: area.permissions.filter((entry) => matchesPermissionQuery(entry, query)) }))
      .filter((group) => group.entries.length > 0),
    [areas, query],
  );
  const shown = visibleAreas.reduce((sum, group) => sum + group.entries.length, 0);
  const unknown = useMemo(() => unknownPermissionIds(index, value), [index, value]);
  const hostLevelLabels = catalogue.hostLevel.map((entry) => t(entry.label));

  const toggle = (entry: PermissionCatalogEntry, checked: boolean) => onChange(setPermissions(value, [entry], checked));

  return (
    <div className="lari-access-checklist">
      <div className="lari-access-checklist__toolbar">
        <label htmlFor={searchId} className="lari-access-checklist__search-label">{t('Search permissions')}</label>
        <Input
          id={searchId}
          className="lari-form-control lari-form-control--full-width"
          allowClear
          prefix={<SearchOutlined aria-hidden="true" />}
          placeholder={t('Search by name, id or description')}
          value={query}
          onChange={(event) => setQuery(event.target.value)}
        />
        <Typography.Text type="secondary" role="status" aria-live="polite" className="lari-access-checklist__count">
          {query.trim() ? t('{shown} of {total} shown', { shown, total }) : t('{total} permissions', { total })}
        </Typography.Text>
      </div>

      {visibleAreas.length === 0 ? (
        <Typography.Text type="secondary">{t('No permission matches “{query}”.', { query: query.trim() })}</Typography.Text>
      ) : null}

      {visibleAreas.map(({ area, entries }) => {
        // Select all acts on the entries that are shown and that the caller can grant: a search narrows it, a disabled one is left alone.
        const changeable = entries.filter((entry) => entry.grantable);
        const state = areaSelectionState(changeable, selected);
        return (
          <fieldset key={area.id} className="lari-access-area" disabled={readOnly}>
            <legend className="lari-access-area__legend">
              <span className="lari-access-area__title">{t(area.label)}</span>
              <Checkbox
                className="lari-access-area__select-all"
                checked={state === 'all'}
                indeterminate={state === 'some'}
                disabled={readOnly || changeable.length === 0}
                aria-label={t('Select all in {area}', { area: t(area.label) })}
                aria-checked={state === 'some' ? 'mixed' : state === 'all'}
                onChange={(event) => onChange(setPermissions(value, changeable, event.target.checked))}
              >
                {t('Select all')}
              </Checkbox>
            </legend>
            <ul className="lari-access-area__list">
              {entries.map((entry) => {
                const checked = selected.has(key(entry.id));
                const locked = !entry.grantable && !checked;
                const describedBy = `${searchId}-${entry.id.replace(/[^a-z0-9]+/gi, '-')}`;
                const tag = sourceTag(entry);
                return (
                  <li key={entry.id} className="lari-access-permission">
                    <Checkbox
                      checked={checked}
                      disabled={readOnly || locked}
                      aria-describedby={describedBy}
                      onChange={(event) => toggle(entry, event.target.checked)}
                    >
                      <span className="lari-access-permission__label">{t(entry.label)}</span>
                      {tag ? <Tag className="lari-access-permission__tag">{t(tag)}</Tag> : null}
                    </Checkbox>
                    <span id={describedBy} className="lari-access-permission__description">
                      {catalogueDescription(entry)}
                      {locked ? <span className="lari-access-permission__reason">{` ${grantReasonText(entry)}`}</span> : null}
                    </span>
                  </li>
                );
              })}
            </ul>
          </fieldset>
        );
      })}

      {unknown.length > 0 && !query.trim() ? (
        <fieldset className="lari-access-area" disabled={readOnly}>
          <legend className="lari-access-area__legend">
            <span className="lari-access-area__title">{t("Not in this server's catalogue")}</span>
          </legend>
          <ul className="lari-access-area__list">
            {unknown.map((id) => (
              <li key={id} className="lari-access-permission">
                <Checkbox
                  checked
                  disabled={readOnly}
                  onChange={() => onChange(value.filter((item) => key(item) !== key(id)))}
                >
                  <span className="lari-access-permission__label">{permissionLabel(id)}</span>
                  <Tag className="lari-access-permission__tag">{t('Unknown to this server')}</Tag>
                </Checkbox>
                <span className="lari-access-permission__description">
                  <code>{id}</code>
                  {' '}{t('It stays in the profile until you untick it.')}
                </span>
              </li>
            ))}
          </ul>
        </fieldset>
      ) : null}

      {catalogue.hostLevel.length > 0 ? (
        <LariAlert tone="note">
          {tn(hostLevelLabels.length, '{names} is granted to people, not to profiles.', '{names} are granted to people, not to profiles.', { names: hostLevelLabels.join(` ${t('and')} `) })}
        </LariAlert>
      ) : null}
    </div>
  );
}
