import { contextHasPermission } from './frontendAccess';
import { SYSTEM_PERMISSIONS } from '../../features/admin/accessControl';
import {
  type FrontendContext,
  type FrontendModuleRegistrationError,
  type RegisteredAdminPermissionGroup,
  type LariNavigationGroup,
  type LariNavigationTrailItem,
  type LariNavigationSection,
  type FrontendNavigationGroup,
  type LariFrontendModule,
  type LariNavigationItem,
  type RegisteredNavigationGroup,
  type RegisteredNavigationItem,
  type RegisteredRoute,
  type ResolvedFrontendRoute,
} from './frontendContracts';

export class FrontendModuleRegistry {
  private readonly modules = new Map<string, LariFrontendModule>();
  private readonly registrationErrors: FrontendModuleRegistrationError[] = [];

  constructor(modules: readonly LariFrontendModule[] = []) {
    modules.forEach((module) => this.register(module));
  }

  get errors(): readonly FrontendModuleRegistrationError[] {
    return this.registrationErrors;
  }

  get registeredModules(): readonly LariFrontendModule[] {
    return Array.from(this.modules.values());
  }

  register(module: LariFrontendModule): boolean {
    const errors = this.validate(module);
    if (errors.length > 0) {
      this.registrationErrors.push(
        ...errors.map((message) => ({ moduleId: module.id || '<unknown>', message }))
      );
      return false;
    }

    this.modules.set(module.id, module);
    return true;
  }

  getActiveModules(context: FrontendContext): readonly LariFrontendModule[] {
    return this.registeredModules.filter((module) => isVisible(module, context));
  }

  /** Permission metadata from every installed module, including tenant-disabled modules. */
  getAdminPermissionGroups(): RegisteredAdminPermissionGroup[] {
    return this.registeredModules
      .flatMap((module) => (module.adminPermissionGroups ?? []).map((group) => ({
        ...group,
        moduleId: module.id,
        permissions: [...group.permissions],
      })))
      .sort((left, right) => (left.order ?? 0) - (right.order ?? 0)
        || left.label.localeCompare(right.label)
        || left.id.localeCompare(right.id));
  }

  getNavigation(context: FrontendContext): RegisteredNavigationGroup[] {
    const groups = new Map<FrontendNavigationGroup, RegisteredNavigationItem[]>();
    const definitions = new Map<FrontendNavigationGroup, LariNavigationGroup>();

    for (const module of this.getActiveModules(context)) {
      for (const definition of module.navigationGroups ?? []) {
        definitions.set(definition.id, mergeGroupDefinitions(definitions.get(definition.id), definition));
      }

      for (const item of module.navigation) {
        if (!isVisible(item, context)) continue;
        const items = groups.get(item.group) ?? [];
        items.push({ ...item, moduleId: module.id });
        groups.set(item.group, items);
      }
    }

    return Array.from(groups.entries())
      .map(([id, items]) => {
        const definition = definitions.get(id);
        return {
          id,
          label: definition?.label ?? humanize(id),
          order: definition?.order ?? 0,
          sections: sortNavigationSections(definition?.sections ?? []),
          path: definition?.path,
          leafWhenSingle: definition?.leafWhenSingle,
          items: items.sort(compareNavigationItems),
        };
      })
      .sort((left, right) => left.order - right.order || left.label.localeCompare(right.label));
  }

  getRoutes(context: FrontendContext): RegisteredRoute[] {
    return this.getActiveModules(context)
      .flatMap((module) => module.routes
        .filter((route) => isVisible(route, context))
        .map((route) => ({ ...route, moduleId: module.id })));
  }

  resolveRoute(path: string, context: FrontendContext): ResolvedFrontendRoute | null {
    for (const route of this.getRoutes(context)) {
      const params = matchPath(route.path, path);
      if (params) return { route, params };
    }

    return null;
  }

  /** The navigation route id that represents the route at `path` (its own id unless it declares a parent). */
  resolveNavigationRouteId(path: string, context: FrontendContext): string | undefined {
    const route = this.resolveRoute(path, context)?.route;
    return route ? (route.navigationRouteId ?? route.id) : undefined;
  }

  /**
   * Labels leading to the route at `path`: the navigation group, the section when the item has one,
   * and the item. A detail route ends at its parent item, which then carries the parent's `path` so
   * the trail can link back to it; the page header appends the current page itself.
   */
  getNavigationTrail(path: string, context: FrontendContext): LariNavigationTrailItem[] {
    const resolved = this.resolveRoute(path, context);
    if (!resolved) return [];
    const navigationRouteId = resolved.route.navigationRouteId ?? resolved.route.id;
    for (const group of this.getNavigation(context)) {
      const item = group.items.find((candidate) => candidate.routeId === navigationRouteId);
      if (!item) continue;
      const trail: LariNavigationTrailItem[] = [group.path ? { label: group.label, path: group.path } : { label: group.label }];
      if (item.section) {
        const section = group.sections.find((candidate) => candidate.id === item.section);
        const sectionLabel = section?.label ?? humanize(item.section);
        // A section named like its group or its item would repeat the same word ("Campaigns / Campaigns").
        const repeats = [group.label, item.label].some((label) => label.trim().toLowerCase() === sectionLabel.trim().toLowerCase());
        if (!repeats) trail.push(section?.path ? { label: sectionLabel, path: section.path } : { label: sectionLabel });
      }
      const isParentItem = navigationRouteId !== resolved.route.id;
      const itemRoute = isParentItem
        ? this.getRoutes(context).find((route) => route.id === navigationRouteId)
        : undefined;
      trail.push(itemRoute ? { label: item.label, path: itemRoute.path } : { label: item.label });
      return trail;
    }
    return [];
  }

  private validate(module: LariFrontendModule): string[] {
    const errors: string[] = [];
    const moduleId = module.id?.trim();

    if (!moduleId) errors.push('Module id is required.');
    if (!module.version?.trim()) errors.push('Module version is required.');
    if (!module.label?.trim()) errors.push('Module label is required.');
    if (moduleId && this.modules.has(moduleId)) {
      errors.push(`Module '${moduleId}' is already registered.`);
    }

    const groupIds = new Set<string>();
    for (const group of module.navigationGroups ?? []) {
      if (!group.id?.trim()) errors.push('Every navigation group must have an id.');
      if (!group.label?.trim()) errors.push(`Navigation group '${group.id}' must have a label.`);
      if (group.order !== undefined && !Number.isFinite(group.order)) {
        errors.push(`Navigation group '${group.id}' must have a finite order.`);
      }
      if (groupIds.has(group.id)) errors.push(`Navigation group '${group.id}' is duplicated in module '${moduleId}'.`);
      groupIds.add(group.id);

      const sectionIds = new Set<string>();
      for (const section of group.sections ?? []) {
        if (!section.id?.trim()) errors.push(`Navigation group '${group.id}' contains a section without an id.`);
        if (!section.label?.trim()) errors.push(`Navigation section '${section.id}' must have a label.`);
        if (section.order !== undefined && !Number.isFinite(section.order)) {
          errors.push(`Navigation section '${section.id}' must have a finite order.`);
        }
        if (sectionIds.has(section.id)) {
          errors.push(`Navigation section '${section.id}' is duplicated in group '${group.id}'.`);
        }
        sectionIds.add(section.id);
      }

      for (const registered of this.registeredModules) {
        const registeredGroup = registered.navigationGroups?.find((candidate) => candidate.id === group.id);
        if (!registeredGroup) continue;
        if (registeredGroup.label !== group.label || (registeredGroup.order ?? 0) !== (group.order ?? 0)) {
          errors.push(`Navigation group '${group.id}' conflicts with module '${registered.id}'.`);
        }
        for (const section of group.sections ?? []) {
          const registeredSection = registeredGroup.sections?.find((candidate) => candidate.id === section.id);
          if (registeredSection && (registeredSection.label !== section.label
            || (registeredSection.order ?? 0) !== (section.order ?? 0))) {
            errors.push(`Navigation section '${section.id}' in group '${group.id}' conflicts with module '${registered.id}'.`);
          }
        }
      }
    }

    const rawAdminPermissionGroups: unknown = module.adminPermissionGroups;
    if (rawAdminPermissionGroups !== undefined && !Array.isArray(rawAdminPermissionGroups)) {
      errors.push('Admin permission groups must be an array.');
    }
    const adminPermissionGroups = Array.isArray(rawAdminPermissionGroups)
      ? rawAdminPermissionGroups as LariFrontendModule['adminPermissionGroups']
      : [];
    const adminPermissionGroupIds = new Set<string>();
    const modulePermissionIds = new Set<string>();
    for (const candidate of adminPermissionGroups ?? []) {
      if (!candidate || typeof candidate !== 'object') {
        errors.push('Every admin permission group must be an object.');
        continue;
      }
      const groupId = typeof candidate.id === 'string' ? candidate.id : '';
      const normalizedGroupId = normalize(groupId);
      const groupLabel = typeof candidate.label === 'string' ? candidate.label : '';
      const displayGroupId = groupId || '<unknown>';
      if (!groupId.trim()) errors.push('Every admin permission group must have an id.');
      else if (groupId !== normalizedGroupId) {
        errors.push(`Admin permission group '${groupId}' must use a lowercase, trimmed id.`);
      }
      if (!groupLabel.trim()) errors.push(`Admin permission group '${displayGroupId}' must have a label.`);
      else if (groupLabel !== groupLabel.trim()) {
        errors.push(`Admin permission group '${displayGroupId}' must have a trimmed label.`);
      }
      if (candidate.order !== undefined && !Number.isFinite(candidate.order)) {
        errors.push(`Admin permission group '${displayGroupId}' must have a finite order.`);
      }
      if (normalizedGroupId && adminPermissionGroupIds.has(normalizedGroupId)) {
        errors.push(`Admin permission group '${groupId}' is duplicated in module '${moduleId}'.`);
      }
      if (normalizedGroupId) adminPermissionGroupIds.add(normalizedGroupId);

      for (const registered of this.registeredModules) {
        const registeredGroup = registered.adminPermissionGroups
          ?.find((knownGroup) => normalize(knownGroup.id) === normalizedGroupId);
        if (registeredGroup) {
          errors.push(`Admin permission group '${groupId}' conflicts with module '${registered.id}'.`);
        }
      }

      if (!Array.isArray(candidate.permissions) || candidate.permissions.length === 0) {
        errors.push(`Admin permission group '${displayGroupId}' must contain at least one permission.`);
        continue;
      }

      const groupPermissionIds = new Set<string>();
      for (const permission of candidate.permissions) {
        const normalizedPermission = typeof permission === 'string' ? normalize(permission) : '';
        if (!normalizedPermission || normalizedPermission !== permission) {
          errors.push(`Admin permission group '${displayGroupId}' contains an empty or untrimmed permission.`);
          continue;
        }
        if (groupPermissionIds.has(normalizedPermission)) {
          errors.push(`Admin permission group '${displayGroupId}' contains duplicate permission '${permission}'.`);
        }
        groupPermissionIds.add(normalizedPermission);
        if (SYSTEM_PERMISSIONS.some((systemPermission) => normalize(systemPermission) === normalizedPermission)) {
          errors.push(`System permission '${permission}' cannot be contributed by module '${moduleId}'.`);
        }
        if (modulePermissionIds.has(normalizedPermission)) {
          errors.push(`Permission '${permission}' is duplicated in module '${moduleId}'.`);
        }
        modulePermissionIds.add(normalizedPermission);

        for (const registered of this.registeredModules) {
          const registeredPermission = registered.adminPermissionGroups
            ?.flatMap((candidate) => candidate.permissions)
            .find((candidate) => normalize(candidate) === normalizedPermission);
          if (registeredPermission) {
            errors.push(`Permission '${permission}' is already contributed by module '${registered.id}'.`);
          }
        }
      }
    }

    const routeIds = new Set<string>();
    const routePaths = new Set<string>();
    for (const route of module.routes ?? []) {
      if (!route.id.trim()) errors.push('Every route must have an id.');
      if (!route.path.startsWith('/')) {
        errors.push(`Route '${route.id}' must use an absolute path.`);
      }
      if (routeIds.has(route.id)) errors.push(`Route '${route.id}' is duplicated.`);
      if (routePaths.has(normalizePath(route.path))) {
        errors.push(`Route path '${route.path}' is duplicated.`);
      }
      if (this.registeredModules.some((registered) => registered.routes
        .some((registeredRoute) => registeredRoute.id === route.id))) {
        errors.push(`Route '${route.id}' is already registered by another module.`);
      }
      if (this.registeredModules.some((registered) => registered.routes
        .some((registeredRoute) => normalizePath(registeredRoute.path) === normalizePath(route.path)))) {
        errors.push(`Route path '${route.path}' is already registered by another module.`);
      }
      routeIds.add(route.id);
      routePaths.add(normalizePath(route.path));
    }
    for (const route of module.routes ?? []) {
      if (route.navigationRouteId !== undefined && !routeIds.has(route.navigationRouteId)) {
        errors.push(`Route '${route.id}' references unknown navigation route '${route.navigationRouteId}'.`);
      }
    }

    const navigationIds = new Set<string>();
    for (const item of module.navigation ?? []) {
      if (!item.id.trim()) errors.push('Every navigation item must have an id.');
      if (navigationIds.has(item.id)) errors.push(`Navigation item '${item.id}' is duplicated.`);
      if (!routeIds.has(item.routeId)) {
        errors.push(`Navigation item '${item.id}' references unknown route '${item.routeId}'.`);
      }
      const group = (module.navigationGroups ?? []).find((candidate) => candidate.id === item.group);
      if (!group) {
        errors.push(`Navigation item '${item.id}' references undeclared group '${item.group}'.`);
      } else if (item.section && !group.sections?.some((section) => section.id === item.section)) {
        errors.push(`Navigation item '${item.id}' references undeclared section '${item.section}' in group '${item.group}'.`);
      }
      navigationIds.add(item.id);
    }

    return errors;
  }
}

function isVisible(
  requirements: {
    requiredPermissions?: readonly string[];
    requiredBackendModule?: string;
    visibleWhen?: (context: FrontendContext) => boolean;
  },
  context: FrontendContext
): boolean {
  if ((requirements.requiredPermissions ?? [])
    .some((permission) => !contextHasPermission(context, permission))) {
    return false;
  }

  if (requirements.requiredBackendModule
    && !context.enabledBackendModules.some((module) => normalize(module) === normalize(requirements.requiredBackendModule!))) {
    return false;
  }

  return requirements.visibleWhen?.(context) ?? true;
}

function compareNavigationItems(left: LariNavigationItem, right: LariNavigationItem): number {
  return (left.order ?? 0) - (right.order ?? 0) || left.label.localeCompare(right.label);
}

function mergeGroupDefinitions(
  current: LariNavigationGroup | undefined,
  next: LariNavigationGroup
): LariNavigationGroup {
  if (!current) return next;
  const sections = new Map<string, LariNavigationSection>();
  [...(current.sections ?? []), ...(next.sections ?? [])].forEach((section) => {
    if (!sections.has(section.id)) sections.set(section.id, section);
  });
  return { ...current, sections: Array.from(sections.values()) };
}

function sortNavigationSections(sections: readonly LariNavigationSection[]): LariNavigationSection[] {
  return [...sections].sort((left, right) => (
    (left.order ?? 0) - (right.order ?? 0) || left.label.localeCompare(right.label)
  ));
}

function humanize(value: string): string {
  return value
    .replace(/[-_]+/g, ' ')
    .replace(/\b\w/g, (character) => character.toUpperCase());
}

function normalize(value: string): string {
  return value.trim().toLowerCase();
}

function normalizePath(path: string): string {
  if (path.length <= 1) return '/';
  return path.replace(/\/+$/, '');
}

function matchPath(pattern: string, path: string): Readonly<Record<string, string>> | null {
  const patternParts = normalizePath(pattern).split('/').filter(Boolean);
  const pathParts = normalizePath(path).split('/').filter(Boolean);
  if (patternParts.length !== pathParts.length) return null;

  const params: Record<string, string> = {};
  for (let index = 0; index < patternParts.length; index += 1) {
    const patternPart = patternParts[index];
    const pathPart = pathParts[index];
    if (patternPart.startsWith(':')) {
      params[patternPart.slice(1)] = decodeURIComponent(pathPart);
    } else if (patternPart !== pathPart) {
      return null;
    }
  }

  return params;
}
