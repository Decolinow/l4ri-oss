import type { ChatMessage, LargeInputRunInfo, LargeInputSummary } from '../../types';

export type { LargeInputSummary };

/**
 * Sizes that shape how long chat text is shown. They mirror the host defaults (`Lari:Chat:*`): a message longer than
 * `LONG_INPUT_FILE_CHARACTERS` is saved as a file for the agent instead of going into the model context.
 */

/** The counter appears once the text is this long, so ordinary messages show nothing extra. */
export const LONG_INPUT_COUNTER_CHARACTERS = 8_000;

/** Default of `Lari:Chat:InlineInputCharacters`: past this the host attaches the text as a file for the agent. */
export const LONG_INPUT_FILE_CHARACTERS = 12_000;

/** A sent message longer than this, or with more lines than `COLLAPSE_LINES`, is shown collapsed. */
export const COLLAPSE_CHARACTERS = 1_200;
export const COLLAPSE_LINES = 12;

/** Expanded text up to this size is formatted as Markdown; a longer one is shown as plain text so the page stays fast. */
export const MARKDOWN_MAX_CHARACTERS = 20_000;

/** About four characters per token, the same estimate the host uses by default. */
export const approximateTokens = (characters: number): number => Math.ceil(characters / 4);

export const countLines = (text: string): number => {
  if (!text) return 0;
  let lines = 1;
  for (let index = text.indexOf('\n'); index !== -1; index = text.indexOf('\n', index + 1)) {
    // A trailing line break does not start another line.
    if (index < text.length - 1) lines += 1;
  }
  return lines;
};

/**
 * What a message that is longer than `threshold` (the host's `InlineInputCharacters`) is shown as when the host has not said
 * anything about it. Scans the text for its lines, so callers keep the result (the chat memoizes it per message).
 */
export const summarizeLargeInput = (
  message: ChatMessage,
  threshold: number = LONG_INPUT_FILE_CHARACTERS,
): LargeInputSummary | null => {
  if (message.largeInput) return message.largeInput;
  if (message.role !== 'user' || message.content.length <= threshold) return null;
  return {
    characters: message.content.length,
    lines: countLines(message.content),
    approxTokens: approximateTokens(message.content.length),
    delivery: 'File',
  };
};

/** The summary of a message the host just saved, from the create-run response: what really happened, not a guess. */
export const largeInputFromRun = (info: LargeInputRunInfo): LargeInputSummary => ({
  fileId: info.fileId,
  fileName: info.fileName,
  characters: info.characters,
  lines: info.lines,
  approxTokens: info.approxTokens,
  delivery: info.delivery,
  local: true,
});

/** The most characters an expanded message puts into the page; the rest is reachable through Download and Copy. */
export const EXPANDED_WINDOW_CHARACTERS = 200_000;

/** The first `characters` of `text`, never ending in the middle of a surrogate pair. */
export const windowOf = (text: string, characters: number = EXPANDED_WINDOW_CHARACTERS): string => {
  if (text.length <= characters) return text;
  let end = characters;
  if (end > 0 && text.charCodeAt(end - 1) >= 0xd800 && text.charCodeAt(end - 1) <= 0xdbff) end -= 1;
  return text.slice(0, end);
};

/** What reading a saved message from the session returns. */
export interface LoadedLargeInput {
  text: string;
  /** True when the saved file changed after it was sent. */
  modifiedSinceSent?: boolean;
}

/** The saved file is gone (the host's retention removed it). */
export class LargeInputExpiredError extends Error {
  constructor() {
    super('The saved message is no longer available.');
    this.name = 'LargeInputExpiredError';
  }
}

/** A loader may return the bare text or the full answer of the host. */
export const toLoadedLargeInput = (value: string | LoadedLargeInput): LoadedLargeInput =>
  typeof value === 'string' ? { text: value } : value;


/** The first characters of `text`, cut at a line break when one is close, never in the middle of a surrogate pair. */
export const previewOf = (text: string, characters: number = COLLAPSE_CHARACTERS): string => {
  if (text.length <= characters) return text;
  let end = characters;
  const lineBreak = text.lastIndexOf('\n', end);
  if (lineBreak > end * 0.6) end = lineBreak;
  else if (end > 0 && text.charCodeAt(end - 1) >= 0xd800 && text.charCodeAt(end - 1) <= 0xdbff) end -= 1;
  return text.slice(0, end);
};

/** True when a sent message is long enough to be shown collapsed. */
export const needsCollapse = (text: string): boolean =>
  text.length > COLLAPSE_CHARACTERS || countLines(text) > COLLAPSE_LINES;

/** The host's limits of one chat message (`GET /api/lari/chat/limits`), read before the first send. */
export interface ChatLimits {
  /** `Lari:Chat:InlineInputCharacters`: a longer message is saved as a file for the agent. */
  inlineInputCharacters: number;
  /** `Lari:Chat:MaxInputCharacters`: a longer message is refused by the host (413). */
  maxInputCharacters: number;
  /** Whether the host takes pictures in a message (`imageUpload` of the same answer); absent on an older host. */
  imageUpload: ImageUploadLimits;
}

/** What the host accepts as a picture in a message: on only when its media store and image sanitizer are both configured. */
export interface ImageUploadLimits {
  enabled: boolean;
  /** `Lari:UserMedia:MaxImageBytes`. */
  maxBytes: number;
  contentTypes: string[];
}

export const IMAGE_UPLOAD_OFF: ImageUploadLimits = { enabled: false, maxBytes: 0, contentTypes: [] };

const parseImageUpload = (value: unknown): ImageUploadLimits => {
  if (typeof value !== 'object' || value === null) return IMAGE_UPLOAD_OFF;
  const { enabled, maxBytes, contentTypes } = value as Record<string, unknown>;
  if (enabled !== true || typeof maxBytes !== 'number' || !(maxBytes > 0) || !Array.isArray(contentTypes)) return IMAGE_UPLOAD_OFF;
  const types = contentTypes.filter((type): type is string => typeof type === 'string' && type.startsWith('image/'));
  return types.length ? { enabled: true, maxBytes, contentTypes: types } : IMAGE_UPLOAD_OFF;
};

/** The limits from the answer of the host, or null when the answer is not the expected shape (an older host, an error body). */
export const parseChatLimits = (value: unknown): ChatLimits | null => {
  if (typeof value !== 'object' || value === null) return null;
  const { inlineInputCharacters, maxInputCharacters, imageUpload } = value as Record<string, unknown>;
  if (typeof inlineInputCharacters !== 'number' || typeof maxInputCharacters !== 'number') return null;
  if (!(inlineInputCharacters > 0) || !(maxInputCharacters >= inlineInputCharacters)) return null;
  return { inlineInputCharacters, maxInputCharacters, imageUpload: parseImageUpload(imageUpload) };
};

/**
 * From how many characters the composer shows its counter: the usual point, or two thirds of the host's inline limit when that
 * is lower, so a host with a small limit still warns before the text becomes a file.
 */
export const counterStartsAt = (inlineThreshold: number): number =>
  Math.min(LONG_INPUT_COUNTER_CHARACTERS, Math.floor((inlineThreshold * 2) / 3));
