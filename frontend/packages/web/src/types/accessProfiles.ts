// Custom access profiles: named sets of permissions of one tenant, and the catalogue of permissions a profile can hold.
// Contract: docs/api/index.md, "Admin - Access profiles" (GET/POST/PUT/DELETE /api/admin/access-profiles, GET /api/admin/permissions).

/** The reference to a profile that user and session answers carry (`profiles`). */
export interface AccessProfileRef {
  id: string;
  name: string;
  builtIn: boolean;
}

/** An access profile as the list and the single routes return it. Built-in profiles are code: `builtIn`, version 0, no author. */
export interface AccessProfile {
  id: string;
  name: string;
  description?: string | null;
  builtIn: boolean;
  /** Permission ids, sorted. */
  permissions: string[];
  /** The optimistic-concurrency token. Built-in profiles have 0. */
  version: number;
  /** Absent from create and update answers: reload the list for the number. */
  userCount?: number;
  createdAt?: string;
  createdBy?: string | null;
  updatedAt?: string;
  updatedBy?: string | null;
}

export interface AccessProfileLimits {
  maxProfiles: number;
  maxPerUser: number;
}

export interface AccessProfileList {
  items: AccessProfile[];
  limits: AccessProfileLimits;
}

/** The body of PUT (the whole definition) and POST (without `version`). */
export interface AccessProfileInput {
  name: string;
  description: string;
  permissions: string[];
}

/** What references a profile; the lists hold the first 50, the counts are the totals. */
export interface AccessProfileUsage {
  users: Array<{ userId: string; displayName: string; email: string; isActive: boolean }>;
  userCount: number;
  agents: Array<{ id: string; name: string }>;
  agentCount: number;
  registrationDefault: boolean;
}

/** The answer of the clone route: the new profile plus the permissions the caller could not copy. */
export interface ClonedAccessProfile extends AccessProfile {
  droppedPermissions?: string[];
}

/** Where a catalogue entry comes from: the platform table (`core`), a tool that declares it, or a module. */
export type PermissionSource = 'core' | 'platform' | 'tool' | 'module' | string;

/** The reason a permission is not grantable by the caller, as `GET /api/admin/permissions` reports it. */
export type PermissionGrantReason = 'not_held' | 'restricted_grant' | 'host_level' | string;

export interface PermissionCatalogEntry {
  id: string;
  label: string;
  description?: string | null;
  source: PermissionSource;
  hostLevel: boolean;
  /** Computed for the caller: they hold it, or are an Administrator and it is tool-defined and not grant-restricted. */
  grantable: boolean;
  /** True when a module declared the permission grant-restricted: only a caller who holds it can grant it, an Administrator included. */
  restrictedGrant?: boolean;
  /** Why the caller cannot grant it (`null` or absent when they can): they do not hold it, it is grant-restricted, or it is host-level. */
  grantReason?: PermissionGrantReason | null;
  declaredBy?: string[];
}

export interface PermissionArea {
  id: string;
  label: string;
  order: number;
  permissions: PermissionCatalogEntry[];
}

export interface PermissionCatalogue {
  areas: PermissionArea[];
  /** The two permissions granted to people on the membership, never to a profile. */
  hostLevel: PermissionCatalogEntry[];
}
