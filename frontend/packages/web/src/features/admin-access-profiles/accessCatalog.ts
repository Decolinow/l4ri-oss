import { permissionLabel } from '../admin/accessControl';
import { t } from '../../i18n';
import type { AccessProfile, AccessProfileRef, PermissionArea, PermissionCatalogEntry, PermissionCatalogue } from '../../types';

/** Pure helpers over the permission catalogue and a profile's permission list; nothing here touches React. */

const key = (id: string) => id.trim().toLowerCase();

/** Every entry of the catalogue (the areas, then the host-level ones), keyed by lower-cased id. */
export function indexCatalogue(catalogue: PermissionCatalogue | null | undefined): ReadonlyMap<string, PermissionCatalogEntry> {
  const index = new Map<string, PermissionCatalogEntry>();
  if (!catalogue) return index;
  for (const area of catalogue.areas) for (const entry of area.permissions) index.set(key(entry.id), entry);
  for (const entry of catalogue.hostLevel) index.set(key(entry.id), entry);
  return index;
}

/** Areas in the order the API gives (`order`, then label), without an empty one. */
export function orderedAreas(catalogue: PermissionCatalogue | null | undefined): PermissionArea[] {
  return [...(catalogue?.areas ?? [])]
    .filter((area) => area.permissions.length > 0)
    .sort((left, right) => left.order - right.order || left.label.localeCompare(right.label));
}

/**
 * The label of a permission: the catalogue's own wording when it lists the id, otherwise the static label of a platform
 * permission, otherwise the id read as words (`permissionLabel`).
 */
export function catalogueLabel(index: ReadonlyMap<string, PermissionCatalogEntry>, id: string): string {
  const label = index.get(key(id))?.label;
  return label ? t(label) : permissionLabel(id);
}

/** The catalogue's description in the reader's language; a tool permission's sentence names the tools, so it is rebuilt. */
export function catalogueDescription(entry: PermissionCatalogEntry): string {
  const tools = entry.source === 'tool' ? entry.declaredBy ?? [] : [];
  if (tools.length === 0) return entry.description ? t(entry.description) : '';
  const names = `${tools.slice(0, 3).join(', ')}${tools.length > 3 ? ', ...' : ''}`;
  return tools.length === 1 ? t('Required by the tool {names}.', { names }) : t('Required by the tools {names}.', { names });
}

/** Only a permission a tool or a module declared carries a source tag; the platform's own are the baseline. */
export function sourceTag(entry: PermissionCatalogEntry): 'tool' | 'module' | null {
  if (entry.source === 'tool') return 'tool';
  if (entry.source === 'module') return 'module';
  return null;
}

/** The ids of a list that the catalogue does not list (a tool that was removed, a typo from an old import). */
export function unknownPermissionIds(index: ReadonlyMap<string, PermissionCatalogEntry>, ids: readonly string[]): string[] {
  return ids.filter((id) => !index.has(key(id)));
}

export function matchesPermissionQuery(entry: PermissionCatalogEntry, query: string): boolean {
  const needle = query.trim().toLowerCase();
  if (!needle) return true;
  return `${entry.label} ${t(entry.label)} ${entry.id} ${entry.description ?? ''} ${catalogueDescription(entry)}`.toLowerCase().includes(needle);
}

export type AreaSelectionState = 'none' | 'some' | 'all';

/** The tri-state of an area's "Select all": over the entries a person can change (`selectable`), not over the disabled ones. */
export function areaSelectionState(
  selectable: readonly PermissionCatalogEntry[],
  selected: ReadonlySet<string>,
): AreaSelectionState {
  if (selectable.length === 0) return 'none';
  const count = selectable.filter((entry) => selected.has(key(entry.id))).length;
  return count === 0 ? 'none' : count === selectable.length ? 'all' : 'some';
}

/** Adds or removes the given entries from a permission list, keeping everything else (including ids the catalogue lacks). */
export function setPermissions(
  current: readonly string[],
  entries: readonly PermissionCatalogEntry[],
  enabled: boolean,
): string[] {
  const touched = new Set(entries.map((entry) => key(entry.id)));
  const kept = current.filter((id) => !touched.has(key(id)));
  return enabled ? [...kept, ...entries.map((entry) => entry.id)] : kept;
}

export interface PermissionDiff {
  added: string[];
  removed: string[];
}

/** What changed between two permission lists, each sorted by id. */
export function diffPermissions(before: readonly string[], after: readonly string[]): PermissionDiff {
  const was = new Set(before.map(key));
  const is = new Set(after.map(key));
  return {
    added: after.filter((id) => !was.has(key(id))).sort(),
    removed: before.filter((id) => !is.has(key(id))).sort(),
  };
}

/**
 * Built-in profiles first, then custom ones by name: the order of the list, whatever order the server answered in.
 */
export function sortProfiles(profiles: readonly AccessProfile[]): AccessProfile[] {
  return [...profiles].sort((left, right) => Number(right.builtIn) - Number(left.builtIn)
    || (left.builtIn ? 0 : left.name.localeCompare(right.name, undefined, { sensitivity: 'base' })));
}

/**
 * True when a profile holds a permission that the catalogue lists and the caller cannot grant. The server refuses to edit such
 * a profile (`403 profile_more_powerful`), so the screen opens it read-only and says why instead of failing on Save.
 */
export function isStrongerThanCaller(
  index: ReadonlyMap<string, PermissionCatalogEntry>,
  permissions: readonly string[],
): boolean {
  return permissions.some((id) => {
    const entry = index.get(key(id));
    return entry !== undefined && !entry.hostLevel && !entry.grantable;
  });
}

/**
 * The profiles of a user answer as references, whatever shape the answer has: objects (`{ id, name, builtIn }`), bare text
 * (an id or a name), or a mix. Entries that are neither are skipped, so a screen never calls a string method on an object.
 */
export function normalizeProfileRefs(value: unknown): AccessProfileRef[] {
  if (!Array.isArray(value)) return [];
  const refs: AccessProfileRef[] = [];
  for (const entry of value) {
    if (typeof entry === 'string') {
      const id = entry.trim();
      if (id) refs.push({ id, name: id, builtIn: false });
    } else if (entry && typeof entry === 'object') {
      const record = entry as Record<string, unknown>;
      const id = typeof record.id === 'string' ? record.id.trim() : '';
      if (!id) continue;
      const name = typeof record.name === 'string' && record.name.trim() ? record.name : id;
      refs.push({ id, name, builtIn: record.builtIn === true });
    }
  }
  return refs;
}
