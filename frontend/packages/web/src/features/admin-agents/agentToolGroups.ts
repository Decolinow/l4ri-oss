import React from 'react';
import { AdminTool, ModuleStatus } from '../../types';
import { moduleLabel } from './moduleNames';
import { t } from '../../i18n';

export interface ToolModuleGroup {
  key: string;
  label: string;
  tools: AdminTool[];
  permissions: string[];
}

export function formatModuleName(moduleName: string) {
  return moduleName.replace(/[-_]+/g, ' ').replace(/\b\w/g, (character) => character.toUpperCase());
}

export function normalizeProviderName(providerName: string) {
  return providerName.trim().toLowerCase();
}

/** The tools of the organization, grouped by the module that provides them. */
export function groupToolsByModule(tools: AdminTool[], modules: ModuleStatus[]): ToolModuleGroup[] {
  const moduleLabels = new Map(
    modules.map((module) => [module.name.toLowerCase(), module.displayName])
  );
  const groups = new Map<string, { label: string; tools: AdminTool[]; permissions: Set<string> }>();

  tools.forEach((tool) => {
    const ownerModule = tool.ownerModule?.trim().toLowerCase();
    const key =
      ownerModule || (tool.source === 'Api' || tool.source === 'Mcp' ? 'integrations' : 'core');
    const label = ownerModule
      ? moduleLabel(ownerModule, moduleLabels.get(ownerModule) || formatModuleName(ownerModule))
      : key === 'integrations'
        ? t('Organization integrations')
        : t('Core platform');
    const group = groups.get(key) || {
      label,
      tools: [],
      permissions: new Set<string>(),
    };

    group.tools.push(tool);
    (tool.requiredPermissions || []).forEach((permission) => group.permissions.add(permission));
    groups.set(key, group);
  });

  return Array.from(groups.entries())
    .sort(([, left], [, right]) => left.label.localeCompare(right.label))
    .map(([key, group]) => ({
      key,
      label: group.label,
      tools: group.tools.sort((left, right) =>
        (left.displayName || left.name).localeCompare(right.displayName || right.name)
      ),
      permissions: Array.from(group.permissions).sort(),
    }));
}
