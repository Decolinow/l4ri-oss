import { vi } from 'vitest';
import type { AccessProfile, PermissionCatalogue } from '../../../../dist/types/index.js';

/** A small catalogue shaped like `GET /api/admin/permissions`: two areas, one tool-declared entry, the host-level pair. */
export const catalogue: PermissionCatalogue = {
  areas: [
    {
      id: 'agents',
      label: 'Agents and runs',
      order: 1,
      permissions: [
        { id: 'lari.runs.execute', label: 'Run agents', description: 'Start runs and chat with agents.', source: 'core', hostLevel: false, grantable: true },
        { id: 'lari.agents.manage', label: 'Manage agents', description: 'Create and edit agents, skills and prompts.', source: 'core', hostLevel: false, grantable: true },
      ],
    },
    {
      id: 'governance',
      label: 'Governance',
      order: 2,
      permissions: [
        { id: 'lari.audit.read', label: 'Read the audit log', description: 'See who changed what.', source: 'core', hostLevel: false, grantable: true },
        { id: 'lari.secrets.manage', label: 'Manage secrets', description: 'Store credentials.', source: 'core', hostLevel: false, grantable: false },
        { id: 'lari.tool.crm.read', label: 'Read the CRM', description: 'Declared by the CRM tool.', source: 'tool', hostLevel: false, grantable: true, declaredBy: ['crm'] },
      ],
    },
  ],
  hostLevel: [
    { id: 'lari.tenants.manage', label: 'Manage organizations', description: 'Host-level.', source: 'core', hostLevel: true, grantable: false },
    { id: 'lari.platform.view', label: 'View platform status', description: 'Host-level.', source: 'core', hostLevel: true, grantable: false },
  ],
};

export const viewer: AccessProfile = {
  id: 'viewer', name: 'Viewer', description: 'Read-only access.', builtIn: true, permissions: ['lari.runs.execute'], version: 0, userCount: 3,
};
export const administrator: AccessProfile = {
  id: 'administrator', name: 'Administrator', description: 'Everything in this tenant.', builtIn: true,
  permissions: ['lari.runs.execute', 'lari.agents.manage', 'lari.audit.read', 'lari.secrets.manage', 'lari.tool.crm.read'], version: 0, userCount: 1,
};
export const auditor: AccessProfile = {
  id: 'apf_auditor', name: 'Auditor', description: 'Reads the audit log.', builtIn: false, permissions: ['lari.audit.read'], version: 4,
  userCount: 2, createdAt: '2026-02-01T10:00:00Z', updatedAt: '2026-03-01T10:00:00Z',
};

export const profileList = {
  items: [administrator, viewer, auditor],
  limits: { maxProfiles: 100, maxPerUser: 10 },
};

export interface RecordedCall { path: string; method: string; body?: Record<string, any> }

/** An `apiFetch` double that answers by path and method and records every call. A handler returns `[status, body]` or a body. */
export function createApiMock(handlers: Record<string, (call: RecordedCall) => unknown>) {
  const calls: RecordedCall[] = [];
  const apiFetch = vi.fn(async (path: string, init?: RequestInit) => {
    const method = (init?.method ?? 'GET').toUpperCase();
    const body = init?.body ? JSON.parse(String(init.body)) as Record<string, any> : undefined;
    const call = { path, method, body };
    calls.push(call);
    const handler = handlers[`${method} ${path}`];
    if (!handler) return { ok: false, status: 404, json: async () => ({ message: `No double for ${method} ${path}` }) } as Response;
    const result = handler(call);
    const [status, payload] = Array.isArray(result) && typeof result[0] === 'number' ? result as [number, unknown] : [200, result];
    return { ok: status >= 200 && status < 300, status, json: async () => payload } as Response;
  });
  return { apiFetch, calls };
}
