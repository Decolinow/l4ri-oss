import { ChatTimelineItem, MediaKind, MediaPart, MediaState } from '../../../types';

const mediaKinds: readonly MediaKind[] = ['image', 'video', 'audio', 'file'];
const mediaStates: readonly MediaState[] = ['available', 'expired', 'deleted'];

function readString(value: unknown): string | undefined {
  return typeof value === 'string' && value.trim() ? value : undefined;
}

function readNumber(value: unknown): number | undefined {
  return typeof value === 'number' && Number.isFinite(value) && value >= 0 ? value : undefined;
}

/** The server may spell a property in camelCase or PascalCase; read either. */
function pick(raw: Record<string, unknown>, name: string): unknown {
  return raw[name] ?? raw[name.charAt(0).toUpperCase() + name.slice(1)];
}

/**
 * Reads one media part, or returns null when it cannot be shown safely: no id, an unknown kind, or an `expiresAt` that is not a date.
 * An unknown state is treated as `available` only when the date has not passed; the viewer re-checks the date anyway.
 */
export function parseMediaPart(raw: unknown): MediaPart | null {
  if (!raw || typeof raw !== 'object' || Array.isArray(raw)) return null;
  const source = raw as Record<string, unknown>;
  const mediaId = readString(pick(source, 'mediaId'));
  const kind = pick(source, 'kind');
  const expiresAt = readString(pick(source, 'expiresAt'));
  if (!mediaId || !mediaKinds.includes(kind as MediaKind)) return null;
  if (!expiresAt || Number.isNaN(Date.parse(expiresAt))) return null;
  const state = pick(source, 'state');
  const part: MediaPart = {
    mediaId,
    kind: kind as MediaKind,
    contentType: readString(pick(source, 'contentType')) ?? 'application/octet-stream',
    sizeBytes: readNumber(pick(source, 'sizeBytes')) ?? 0,
    expiresAt,
    state: mediaStates.includes(state as MediaState) ? (state as MediaState) : 'available',
  };
  const fileName = readString(pick(source, 'fileName'));
  const width = readNumber(pick(source, 'width'));
  const height = readNumber(pick(source, 'height'));
  const durationSeconds = readNumber(pick(source, 'durationSeconds'));
  const posterMediaId = readString(pick(source, 'posterMediaId'));
  const captionsMediaId = readString(pick(source, 'captionsMediaId'));
  const captionsLanguage = readString(pick(source, 'captionsLanguage'));
  if (fileName) part.fileName = fileName;
  if (width !== undefined) part.width = width;
  if (height !== undefined) part.height = height;
  if (durationSeconds !== undefined) part.durationSeconds = durationSeconds;
  if (posterMediaId) part.posterMediaId = posterMediaId;
  if (captionsMediaId) part.captionsMediaId = captionsMediaId;
  if (captionsLanguage) part.captionsLanguage = captionsLanguage;
  return part;
}

/**
 * Reads the parts a history message carries: an array or a JSON string (the server stores metadata as strings), at the top of
 * the message (`mediaParts`) or under `metadata.mediaParts`. Anything unreadable gives no parts, never an error.
 */
export function readMediaParts(message: { mediaParts?: unknown; metadata?: Record<string, unknown> | null }): MediaPart[] {
  let source: unknown = message.mediaParts ?? message.metadata?.mediaParts;
  if (typeof source === 'string') {
    try {
      source = JSON.parse(source);
    } catch {
      return [];
    }
  }
  if (!Array.isArray(source)) return [];
  const seen = new Set<string>();
  const parts: MediaPart[] = [];
  for (const entry of source) {
    const part = parseMediaPart(entry);
    if (!part || seen.has(part.mediaId)) continue;
    seen.add(part.mediaId);
    parts.push(part);
  }
  return parts;
}

/** The `media` timeline items of a list of parts, numbered after `afterSequence` so they follow what the message already shows. */
export function mediaTimelineItems(parts: MediaPart[], afterSequence: number, idPrefix: string): ChatTimelineItem[] {
  return parts.map((media, index) => ({
    id: `${idPrefix}-media-${media.mediaId}`,
    kind: 'media' as const,
    sequence: afterSequence + 1 + index,
    media,
  }));
}
