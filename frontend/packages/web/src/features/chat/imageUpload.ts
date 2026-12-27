import { ChatImageAttachment } from '../../types';
import { ImageUploadLimits } from './longInput';
import { parseRetryAfter } from '../../services/http/retryAfter';
import { refusalReason, uploadFailureMessage } from './uploadRefusal';
import { t } from '../../i18n';

/** One picture per message: the host stores it once and the agent is told about it, so a second one would only compete for the model's attention. */
export const MAX_IMAGES_PER_MESSAGE = 1;

export const isUploadableImage = (file: File, limits: ImageUploadLimits): boolean =>
  limits.enabled && limits.contentTypes.includes(file.type.toLowerCase());

export const formatMegabytes = (bytes: number): string => {
  const megabytes = bytes / (1024 * 1024);
  return `${megabytes >= 10 ? Math.round(megabytes) : Math.round(megabytes * 10) / 10} MB`;
};

export type ImageUploadResult =
  | { ok: true; image: ChatImageAttachment }
  | { ok: false; error: string; throttledUntil?: Date | null };

type ApiFetch = (path: string, init?: RequestInit) => Promise<Response>;

const refusalMessage = async (response: Response, fileName: string, limits: ImageUploadLimits): Promise<string> => {
  let body: { code?: string; minShortSide?: number; maxLongSide?: number } = {};
  const unread = response.clone();
  try {
    body = await response.json();
  } catch {
    // An error without a JSON body falls back to the generic text below.
  }
  switch (body.code) {
    case 'image_too_large': return t('{name} is larger than {size}.', { name: fileName, size: formatMegabytes(limits.maxBytes) });
    case 'image_type_not_supported': return t('{name} is not a PNG, JPEG or WebP image.', { name: fileName });
    case 'image_animated': return t('{name} is animated. Attach a still image.', { name: fileName });
    case 'image_trailing_data': return t('{name} has extra data after the picture and was refused.', { name: fileName });
    case 'image_dimensions':
      return t('{name} must be at least {min} px on its shorter side and at most {max} px on its longer side.', { name: fileName, min: body.minShortSide ?? 256, max: body.maxLongSide ?? 4096 });
    case 'user_media_quota_exceeded': return t('Your stored pictures are over the limit. Remove older ones, then try again.');
    default: return uploadFailureMessage(fileName, await refusalReason(unread));
  }
};

/** Uploads one picture to the host; the answer says what to show instead of throwing for the cases the person can fix. */
export const uploadChatImage = async (file: File, limits: ImageUploadLimits, apiFetch: ApiFetch): Promise<ImageUploadResult> => {
  if (file.size <= 0) return { ok: false, error: t('{name} is empty.', { name: file.name }) };
  if (file.size > limits.maxBytes) return { ok: false, error: t('{name} is larger than {size}.', { name: file.name, size: formatMegabytes(limits.maxBytes) }) };
  const form = new FormData();
  form.append('file', file);
  const response = await apiFetch('/api/lari/media/uploads', { method: 'POST', body: form });
  if (response.status === 429) {
    return { ok: false, error: t('Too many uploads sent recently.'), throttledUntil: parseRetryAfter(response.headers.get('Retry-After')) };
  }
  if (!response.ok) return { ok: false, error: await refusalMessage(response, file.name, limits) };
  const body = await response.json() as Partial<ChatImageAttachment>;
  if (typeof body.mediaId !== 'string') return { ok: false, error: t('Could not attach {name}. Select it again to retry.', { name: file.name }) };
  return {
    ok: true,
    image: {
      mediaId: body.mediaId,
      fileName: file.name,
      contentType: body.contentType ?? file.type,
      sizeBytes: body.sizeBytes ?? file.size,
      width: body.width ?? 0,
      height: body.height ?? 0,
      previewUrl: URL.createObjectURL(file),
    },
  };
};
