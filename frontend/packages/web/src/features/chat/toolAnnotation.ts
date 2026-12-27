import { withDeviceNames } from './approvalSummary';
import { t } from '../../i18n';
import { agentDisplayName } from '../../utils/agentName';

/** An attached file is stored under `uploads/`; a label names the file, not where it was put. */
const withoutUploadFolders = (text: string): string => text.replace(/(?:\.?\/)?\buploads\/(?:[^\s/]+\/)*/g, '');

/** The readable copy the file store keeps of an attachment is named by its id, which says nothing to a person. */
const STORED_ATTACHMENT = /\b[0-9a-f]{32}(?:\.\w+)*\.extracted\.txt\b/gi;

function personWords(label: string, template: string): string {
  if (label.search(STORED_ATTACHMENT) < 0) return label;
  return /^reading file\b/i.test(template) ? t('Reading the attached file') : label.replace(STORED_ATTACHMENT, t('attached file'));
}

/** Several reads of attachments share one label: each step says which of them it is. */
export function numberAttachmentSteps(label: string, position: number, total: number): string {
  return total > 1 && label === t('Reading the attached file') ? t('Reading attached file {position} of {total}', { position, total }) : label;
}

/** Fills `${name}` and `{{name}}` from the arguments; `undefined` when one of them has no usable value. */
function fillFromArguments(template: string, serializedArguments: string): string | undefined {
  let args: unknown;
  try {
    args = JSON.parse(serializedArguments) as unknown;
  } catch {
    args = undefined;
  }

  const getValue = (path: string): unknown => {
    return path.split('.').reduce<unknown>((current, key) => {
      if (Array.isArray(current) && key === 'count') return current.length;
      if (!current || typeof current !== 'object') return undefined;
      return (current as Record<string, unknown>)[key];
    }, args);
  };

  let unresolved = false;
  const formatted = template.replace(/\$\{([\w.-]+)\}\$?|\{\{([\w.-]+)\}\}/g, (_match, dollarKey: string | undefined, braceKey: string | undefined) => {
    const key = dollarKey || braceKey || '';
    const value = getValue(key);
    let text = '';
    if (typeof value === 'string' || typeof value === 'number' || typeof value === 'boolean') {
      // An agent is stored under its identifier; a person reads its registered name.
      text = key === 'agent' ? agentDisplayName(String(value)) : String(value);
    } else if (Array.isArray(value)) {
      text = value.filter((entry) => ['string', 'number', 'boolean'].includes(typeof entry)).join(', ');
    }
    if (!text.trim()) unresolved = true;
    return text;
  });
  if (unresolved) return undefined;

  return withoutUploadFolders(formatted.replace(/\s+/g, ' ').trim()) || undefined;
}

/**
 * Render a tool-authored annotation with values from the JSON arguments. A label whose placeholder has no value (missing,
 * empty or not a scalar, as for a call that failed argument validation) is dropped, so the caller shows the tool name instead
 * of a half-filled label.
 *
 * The English template is the translation key, as for every other text: when the catalog of the user's language has it, the
 * translation is filled here. Otherwise `renderedByServer`, the label the runtime rendered from the same arguments, wins.
 */
export function formatToolAnnotation(
  annotation: string | undefined,
  serializedArguments: string,
  renderedByServer?: string,
): string | undefined {
  const template = annotation?.trim();
  const label = pickLabel(template, serializedArguments, renderedByServer);
  if (label === undefined) return undefined;
  const words = personWords(label, template ?? '');
  return template?.includes('${entityId}') ? withDeviceNames(words) : words;
}

function pickLabel(template: string | undefined, serializedArguments: string, renderedByServer?: string): string | undefined {
  const translated = template ? t(template) : undefined;
  if (translated && translated !== template) {
    const filled = fillFromArguments(translated, serializedArguments);
    if (filled) return filled;
  }

  const rendered = renderedByServer && withoutUploadFolders(renderedByServer.replace(/\s+/g, ' ').trim());
  if (rendered) return rendered;
  return template ? fillFromArguments(template, serializedArguments) : undefined;
}
