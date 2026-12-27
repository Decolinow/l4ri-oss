import { t } from '../../i18n';
/**
 * Why the host refused a file, in its own words. `null` means the failure is not about the file (the host is busy or failed),
 * so sending it again can work.
 */
export async function refusalReason(response: Response): Promise<string | null> {
  if (response.status >= 500 || response.status === 408 || response.status === 429) return null;
  let body: unknown = null;
  try {
    body = await response.json();
  } catch {
    // A refusal without a JSON body says nothing more than its status.
  }
  const fields = body && typeof body === 'object' ? body as { code?: unknown; message?: unknown; detail?: unknown; title?: unknown } : {};
  const said = [body, fields.message, fields.detail, fields.title]
    .find((value): value is string => typeof value === 'string' && value.trim().length > 0);
  // An older host says it only in its technical message.
  if (fields.code === 'document_type_unsupported' || said?.includes('No parser registered for extension')) {
    return t('this type of file cannot be read. Send a PDF, Word, Excel, PowerPoint, text, Markdown or HTML file.');
  }
  if (said) return said.trim();
  return response.status === 413 ? t('The file is too large.') : t('The server refused this file.');
}

export const uploadFailureMessage = (fileName: string, reason: string | null): string => reason === null
  ? t('Could not attach {name}. Select it again to retry.', { name: fileName })
  : t('Could not attach {name}: {reason}', { name: fileName, reason });
