import { t } from '../../i18n';
import { translateLabel } from '../tool-arguments/argumentLabels';
import { ACTION_LABELS } from '../home/types';
import { readableDates } from '../../utils/isoDates';
/**
 * What a person needs to decide a paused tool call: a sentence ("Waiting for your approval of Generate image with prompt
 * "A sunrise", aspect ratio 4:5.") and a few labelled rows built from the call's JSON arguments. Ids, empty values and
 * nested objects stay out of the sentence and the rows; the raw JSON remains available under Technical details.
 */

export interface ApprovalArgumentRow {
  /** The key as words ("aspectRatio" gives "Aspect ratio"). */
  label: string;
  value: string;
}

export interface ApprovalArguments {
  /** Every argument with a value, nested ones included, in the order of the arguments (at most `MAX_ROWS`). */
  rows: ApprovalArgumentRow[];
  /** How many values are not shown as a row (empty ones, rows past the limit); the raw JSON has them. */
  hidden: number;
  /** A short clause for the sentence ("prompt “A sunrise”, aspect ratio 4:5"), empty when nothing is readable. */
  summary: string;
}

const MAX_ROWS = 30;
const MAX_DEPTH = 3;
const MAX_SUMMARY_ITEMS = 2;
const MAX_SUMMARY_VALUE = 48;

const UUID_LIKE = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
const OPAQUE_ID = /^[A-Za-z0-9_-]{20,}$/;
const ID_KEY = /(^|[_\s-])id$|[a-z0-9]Id$/;

/** "aspectRatio", "aspect_ratio" and "aspect-ratio" all read "Aspect ratio". */
export function humanizeKey(key: string): string {
  const words = key
    .replace(/([a-z0-9])([A-Z])/g, '$1 $2')
    .replace(/[._-]+/g, ' ')
    .replace(/\s+/g, ' ')
    .trim()
    .toLowerCase();
  return words ? translateLabel(words.charAt(0).toUpperCase() + words.slice(1)) : key;
}

function clamp(text: string, max: number): string {
  const flat = text.replace(/\s+/g, ' ').trim();
  return flat.length > max ? `${flat.slice(0, max - 1).trimEnd()}…` : flat;
}

/** A readable name for one value of the argument `key`, or nothing to show the value as it is. */
export type ArgumentNamer = (key: string, value: string) => string | null | undefined;

function scalarText(value: unknown): string | undefined {
  if (typeof value === 'string') return readableDates(value.trim()) || undefined;
  if (typeof value === 'number' || typeof value === 'boolean') return String(value);
  return undefined;
}

/** The values of a scalar or of a list of scalars; nothing for anything else. */
function scalarTexts(value: unknown): string[] | undefined {
  const entries = Array.isArray(value) ? value : [value];
  const texts = entries.map(scalarText);
  return texts.length > 0 && texts.every((text) => text !== undefined) ? texts as string[] : undefined;
}

function hostName(key: string, value: string, namer: ArgumentNamer | undefined): string | undefined {
  if (!namer) return undefined;
  try {
    const name = namer(key, value);
    return typeof name === 'string' ? name.trim() || undefined : undefined;
  } catch {
    return undefined;
  }
}

function isIdentifier(key: string, text: string): boolean {
  return UUID_LIKE.test(text) || (ID_KEY.test(key) && OPAQUE_ID.test(text));
}

interface ArgumentValue extends ApprovalArgumentRow {
  identifier: boolean;
}

/** Appends the values under `key` as rows ("Message › Subject"); returns how many values cannot be shown. */
function collectValues(label: string, key: string, value: unknown, depth: number, rows: ArgumentValue[], namer?: ArgumentNamer): number {
  const texts = scalarTexts(value);
  if (texts) {
    const names = texts.map((text) => hostName(key, text, namer));
    const text = texts.map((raw, index) => names[index] ?? raw).join(', ');
    // A value the host named reads as a thing, so it may appear in the sentence.
    const identifier = names.every((name) => name === undefined) && isIdentifier(key, text);
    rows.push({ label, value: text, identifier });
    return 0;
  }
  if (!value || typeof value !== 'object') return 1;
  const entries = Array.isArray(value)
    ? value.map((entry, index) => [String(index + 1), entry] as const)
    : Object.entries(value as Record<string, unknown>);
  if (entries.length === 0) return 1;
  if (depth >= MAX_DEPTH) {
    rows.push({ label, value: JSON.stringify(value), identifier: false });
    return 0;
  }
  return entries.reduce((hidden, [childKey, child]) => hidden + collectValues(
    `${label} › ${Array.isArray(value) ? childKey : humanizeKey(childKey)}`,
    Array.isArray(value) ? key : childKey,
    child,
    depth + 1,
    rows,
    namer,
  ), 0);
}

export function describeToolArguments(serialized: string | undefined, namer?: ArgumentNamer): ApprovalArguments {
  let parsed: unknown;
  try {
    parsed = JSON.parse(serialized ?? '');
  } catch {
    return { rows: [], hidden: 0, summary: '' };
  }
  if (!parsed || typeof parsed !== 'object' || Array.isArray(parsed)) return { rows: [], hidden: 0, summary: '' };

  const values: ArgumentValue[] = [];
  let hidden = 0;
  // A home call names its device: its action is an identifier such as "open_cover" and reads in words.
  const homeCall = 'entityId' in parsed;
  for (const [key, value] of Object.entries(parsed as Record<string, unknown>)) {
    const action = homeCall && (key === 'action' || key === 'service') && typeof value === 'string' ? ACTION_LABELS[value] : undefined;
    const device = homeCall && key === 'entityId' && typeof value === 'string';
    hidden += collectValues(device ? t('Device') : humanizeKey(key), key,
      action ? t(action) : device ? deviceName(value) : value, 1, values, namer);
  }
  const shown = values.slice(0, MAX_ROWS);
  // An identifier is listed, since it is part of what will be sent, but it says nothing in the sentence.
  const summary = shown
    .filter((row) => !row.identifier)
    .slice(0, MAX_SUMMARY_ITEMS)
    .map((row) => {
      const text = clamp(row.value, MAX_SUMMARY_VALUE);
      // Free text is quoted so it reads as the thing itself; short values (ratios, numbers, flags) stay bare.
      return `${row.label.toLowerCase()} ${/\s/.test(text) || text.length > 14 ? `“${text}”` : text}`;
    })
    .join(', ');
  // A row carries the whole value: the person approves all of it.
  const rows = shown.map((row) => ({ label: row.label, value: row.value }));
  return { rows, hidden: hidden + values.length - shown.length, summary };
}

/** "cover.garage_door" reads "Garage door"; the raw id stays under Technical details. */
export function deviceName(entityId: string): string {
  const words = entityId.slice(entityId.indexOf('.') + 1).replace(/_+/g, ' ').trim();
  return words ? words.charAt(0).toUpperCase() + words.slice(1) : entityId;
}

/** A sentence about a home call with the device written in words where the tool wrote its id. */
export function withDeviceNames(sentence: string | undefined): string | undefined {
  return sentence?.replace(HOME_ENTITY_ID, (id) => deviceName(id));
}

const HOME_ENTITY_ID =
  /\b(?:alarm_control_panel|automation|climate|cover|fan|humidifier|light|lock|media_player|scene|script|siren|switch|vacuum|valve|water_heater)\.[a-z0-9_]+/g;

/** The tool name as words for a sentence: "media_generate_image" gives "Media generate image". */
export function toolNameAsWords(name: string): string {
  return humanizeKey(name) || t('a tool');
}

/**
 * The sentence above the Deny and Approve buttons. A label the tool or the runtime wrote for this very call (the server
 * rendered `annotationText`) is the best description and is used as is; otherwise the sentence names the tool and the
 * most telling arguments.
 */
export function approvalSentence({ toolLabel, annotation, summary }: {
  toolLabel: string;
  annotation?: string;
  summary: string;
}): string {
  const annotated = annotation?.replace(/\s+/g, ' ').trim();
  if (annotated) return t('Waiting for your approval: {action}.', { action: annotated.replace(/[.\s]+$/, '') });
  return summary
    ? t('Waiting for your approval of {tool} with {details}.', { tool: toolLabel, details: summary })
    : t('Waiting for your approval of {tool}.', { tool: toolLabel });
}

/** One scene of a story video script, as the person reads it before approving. */
export interface StoryScene {
  narration: string;
  shot?: string;
  lipSync: boolean;
  seconds?: number;
  /** The place of the scene, from 1; absent in a script without places. */
  sequence?: number;
  location?: string;
  /** How the scene starts: seam, cut, dissolve or passage. */
  transition?: string;
}

/** The script of a story video that waits for approval, as the server stored it. */
export interface StoryScript {
  scenes: StoryScene[];
  character?: string;
  voice?: string;
  wallMinutes?: number;
  gpuMinutes?: number;
  remainingToday?: number;
  warnings: string[];
  /** How each name is said, when the script changes it: the name and its sounds. */
  pronunciations: Array<{ name: string; sounds: string }>;
  /** The attached picture used as the face, and where it is declared to come from. */
  picture?: { mediaId: string; origin: string };
}

const asRecord = (value: unknown): Record<string, unknown> | undefined =>
  value && typeof value === 'object' && !Array.isArray(value) ? value as Record<string, unknown> : undefined;
const asText = (value: unknown): string | undefined => typeof value === 'string' && value.trim() ? value.trim() : undefined;
const asCount = (value: unknown): number | undefined => typeof value === 'number' && Number.isFinite(value) && value >= 0 ? value : undefined;

/** Reads a stored script (an object or its JSON); null without at least one scene with narration, so nothing partial is approved. */
export function parseStoryScript(raw: unknown): StoryScript | null {
  let parsed = raw;
  if (typeof raw === 'string') {
    try {
      parsed = JSON.parse(raw);
    } catch {
      return null;
    }
  }
  const source = asRecord(parsed);
  if (!source || !Array.isArray(source.scenes) || source.scenes.length === 0) return null;
  const scenes: StoryScene[] = [];
  for (const entry of source.scenes) {
    const scene = asRecord(entry);
    const narration = asText(scene?.narration);
    if (!scene || !narration) return null;
    scenes.push({
      narration, shot: asText(scene.shot), lipSync: scene.lipSync === true, seconds: asCount(scene.seconds),
      sequence: asCount(scene.sequence) || undefined, location: asText(scene.location), transition: asText(scene.transition),
    });
  }
  const estimate = asRecord(source.estimate);
  const picture = asRecord(source.picture);
  const mediaId = asText(picture?.mediaId);
  // A part of the script that cannot be read is not approved blind.
  if (source.picture != null && !mediaId) return null;
  return {
    pronunciations: Object.entries(asRecord(source.pronunciations) ?? {})
      .map(([name, sounds]) => ({ name, sounds: asText(sounds) ?? '' })),
    picture: mediaId ? { mediaId, origin: asText(picture?.origin) ?? '' } : undefined,
    scenes,
    character: asText(source.character),
    voice: asText(source.voiceName) ?? asText(source.voicePreset),
    wallMinutes: asCount(estimate?.wallMinutes),
    gpuMinutes: asCount(estimate?.gpuMinutes),
    remainingToday: asCount(source.remainingToday),
    warnings: Array.isArray(source.warnings) ? source.warnings.map(asText).filter((text): text is string => !!text) : [],
  };
}
