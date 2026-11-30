// The pure parts of the fixture engine (no network): the content hash, where the hash is stored on each kind of object, and the
// plan (create, update or leave alone). Unit-tested in scripts/tests/real-tests-fixtures.test.mjs.
import { createHash } from 'node:crypto';

/** Every stable object of the base data starts with this prefix; transient per-scenario objects use TMP_PREFIX. */
export const PREFIX = 'lari-demo-';
export const TMP_PREFIX = 'lari-demo-tmp-';
/**
 * The objects the persistence suite keeps between its two phases (a host update in between): a stable name too, but NOT swept at the start of a
 * run like a transient object (that would delete them before the verify phase); the verify phase removes them, and cleanup.mjs does when it was never run.
 */
export const PERSIST_PREFIX = 'lari-persist-';
/** The same prefixes for the names that must be identifiers (managed API tools, MCP servers): hyphens become underscores. */
export const IDENT_PREFIX = 'lari_demo_';
export const IDENT_TMP_PREFIX = 'lari_demo_tmp_';

/** JSON with sorted object keys and no insignificant whitespace: equal values give equal text whatever the key order. */
export function stableStringify(value) {
  if (value === undefined) return 'null';
  if (value === null || typeof value !== 'object') return JSON.stringify(value);
  if (Array.isArray(value)) return `[${value.map(stableStringify).join(',')}]`;
  const keys = Object.keys(value).filter((key) => value[key] !== undefined).sort();
  return `{${keys.map((key) => `${JSON.stringify(key)}:${stableStringify(value[key])}`).join(',')}}`;
}

/** SHA-256 hex of a text or a Buffer. */
export const sha256 = (data) => createHash('sha256').update(data).digest('hex');

/** The content hash of a desired definition: 12 hex characters of the SHA-256 of its stable JSON. */
export const hashOf = (spec) => sha256(stableStringify(spec)).slice(0, 12);

/** The hash of a corpus document: its file content and the chunking settings it is indexed with. */
export const documentHash = (content, chunking = {}) => hashOf({ sha256: sha256(content), chunking });

// ---- where the hash is stored -------------------------------------------------------------------------------------
// agents, skills, prompts: a tag `fixture:<hash>`; documents: the same tag in their tag list; tools, memory policies and
// collections have no tag list: the description ends with ` [fixture:<hash>]`; an MCP server has neither: it is compared field by field.

export const TAG_PREFIX = 'fixture:';
const SUFFIX = /\s*\[fixture:([0-9a-f]{12})\]\s*$/;

export const hashTag = (hash) => `${TAG_PREFIX}${hash}`;

/** The hash stored in a tag list, or null. */
export function hashFromTags(tags) {
  const tag = (tags ?? []).find((entry) => typeof entry === 'string' && entry.startsWith(TAG_PREFIX));
  return tag ? tag.slice(TAG_PREFIX.length) : null;
}

/** The tag list to store: the declared tags plus the hash tag (any older hash tag is replaced). */
export function tagsWithHash(tags, hash) {
  return [...(tags ?? []).filter((entry) => !String(entry).startsWith(TAG_PREFIX)), hashTag(hash)];
}

/** The description to store: the text without an older marker, then ` [fixture:<hash>]`. */
export const descriptionWithHash = (description, hash) => `${String(description ?? '').replace(SUFFIX, '').trimEnd()} [fixture:${hash}]`;

/** The hash stored at the end of a description, or null. */
export const hashFromDescription = (description) => SUFFIX.exec(String(description ?? ''))?.[1] ?? null;

/** The description as the manifest wrote it (without the marker). */
export const stripDescription = (description) => String(description ?? '').replace(SUFFIX, '');

/**
 * The comparable view of a managed API tool: the fields the manifest declares, normalized the way the host returns them. An API tool has
 * no tag list and its description is read by the model, so no marker is written into it: the live tool is compared field by field.
 */
export function normalizeApiTool(tool) {
  const list = (items) => [...(items ?? [])].map(String).sort();
  return {
    name: tool.name,
    description: tool.description ?? '',
    httpMethod: tool.httpMethod,
    endpointTemplate: tool.endpointTemplate,
    bodyTemplate: tool.bodyTemplate ?? null,
    headers: tool.headers ?? {},
    parameters: (tool.parameters ?? []).map((parameter) => ({ name: parameter.name, description: parameter.description ?? '', type: parameter.type, isRequired: Boolean(parameter.isRequired), defaultValue: parameter.defaultValue ?? null })),
    isEnabled: Boolean(tool.isEnabled),
    risk: String(tool.risk),
    requiresApproval: Boolean(tool.requiresApproval),
    requiredRoles: list(tool.requiredRoles),
    requiredPermissions: list(tool.requiredPermissions),
    timeoutSeconds: tool.timeoutSeconds,
    annotation: tool.annotation ?? '',
    executionMode: tool.executionMode
  };
}

/** True when the live hybrid search settings of a collection differ from the declared ones (a scenario that was killed before it put them back). */
export function hybridDrift(live, desired) {
  if (!desired) return false;
  return Object.keys(desired).some((key) => (live?.[key] ?? null) !== (desired[key] ?? null));
}

/** The text that marks a collection registered before its embedding size could be measured. */
export const PROVISIONAL_TEXT = 'Embedding size provisional: measured when the first provider key is registered.';

// ---- the plan ------------------------------------------------------------------------------------------------------

export const CREATED = 'created';
export const UPDATED = 'updated';
export const UNCHANGED = 'unchanged';

/** What to do with an object: `create` when it does not exist, `update` when its stored hash differs, `unchanged` when equal. */
export function planAction(liveExists, liveHash, desiredHash) {
  if (!liveExists) return 'create';
  return liveHash === desiredHash ? 'unchanged' : 'update';
}

/**
 * Plans the documents of a collection. `desired` is [{ title, hash }]; `live` is the documents the collection holds
 * [{ id, title, status, hash }] (hash from the tag). A document is uploaded when it is missing, Failed or has another hash; an
 * unchanged Ready (or still Processing) one costs nothing. Live documents that are not declared are reported, never deleted.
 *
 * The server keeps one document per CONTENT in a collection (409 rag_document_duplicate; `?replace=true` updates the document that holds the
 * same content). The title is not a key: a changed file is added as a NEW document and the old copy stays. So the other live copies of a
 * declared title are `staleIds` of a replaced item, and `stale` for an unchanged one; the caller deletes them once the new content is accepted.
 */
export function planDocuments(desired, live) {
  const byTitle = new Map();
  for (const doc of live) {
    const list = byTitle.get(doc.title) ?? [];
    list.push(doc);
    byTitle.set(doc.title, list);
  }
  const plan = { upload: [], replace: [], unchanged: [], retry: [], extra: [], stale: [] };
  const wanted = new Set();
  for (const item of desired) {
    wanted.add(item.title);
    const docs = byTitle.get(item.title) ?? [];
    const good = docs.find((doc) => doc.status !== 'Failed' && doc.hash === item.hash);
    if (good) {
      plan.unchanged.push({ ...item, id: good.id, status: good.status });
      // Copies of an older content left by an earlier run: removed so the title is registered once.
      for (const doc of docs) if (doc.id !== good.id) plan.stale.push({ id: doc.id, title: doc.title });
    } else if (docs.length === 0) {
      plan.upload.push(item);
    } else {
      // Another content hash, or only Failed copies: the new content is uploaded (replace=true updates a document that holds the same
      // content in place) and every other copy of the title is deleted once the upload is accepted.
      plan.replace.push({ ...item, replaces: docs[0].id, staleIds: docs.map((doc) => doc.id), reason: docs.every((doc) => doc.status === 'Failed') ? 'failed' : 'changed' });
    }
  }
  for (const doc of live) if (!wanted.has(doc.title)) plan.extra.push({ id: doc.id, title: doc.title });
  return plan;
}

/** Counts of the statuses of a list of fixture results, for the summary line. */
export function countStatuses(results) {
  const counts = { created: 0, updated: 0, unchanged: 0, skipped: 0, missing: 0, error: 0 };
  for (const result of results) counts[result.status] = (counts[result.status] ?? 0) + 1;
  return counts;
}
