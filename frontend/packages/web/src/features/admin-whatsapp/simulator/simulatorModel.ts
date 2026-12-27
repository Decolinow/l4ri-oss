import { msg, t } from '../../../i18n';

export const SIMULATOR_API = '/api/admin/channels/whatsapp/simulator';

export interface SimulatedPhone {
  id: string;
  name: string;
  /** Masked by the server: the whole number never comes back. */
  number: string;
  bsuid: string | null;
  onlyBsuid: boolean;
}

export interface SimulatedButton {
  id: string;
  title: string;
}

export interface SimulatedMessage {
  id: string;
  inbound: boolean;
  type: string;
  text: string;
  buttons: SimulatedButton[];
  status: string | null;
  at: string;
  replyToId: string | null;
}

export interface SimulatedTemplate {
  name: string;
  status: string;
  category: string;
}

export interface SimulatorState {
  phones: SimulatedPhone[];
  templates: SimulatedTemplate[];
  spend: { delivered: Record<string, number>; freeServiceUsed: number; totalBrl: number };
}

export interface SimulatorStep {
  at: string;
  direction: string;
  payload: string;
  result: string;
}

export interface SimulatedInbound {
  phoneId: string;
  kind: string;
  text?: string;
  replyToId?: string;
  buttonId?: string;
}

/** The templates Lari sends, by the name a person reads. The simulator starts with an empty catalogue. */
export const KNOWN_TEMPLATES: ReadonlyArray<{ name: string; label: string }> = [
  { name: 'lari_aprovacao_pendente', label: msg('Approval waiting') },
  { name: 'lari_revisao_pendente', label: msg('Publication waiting for review') },
  { name: 'lari_aviso_gasto', label: msg('Spend at 80%') },
];

export function templateLabel(name: string): string {
  const known = KNOWN_TEMPLATES.find((template) => template.name === name);
  return known ? t(known.label) : name;
}

/** A free number of the +55 00 range, which does not exist: the next phone's suggestion. */
export const suggestedNumber = (phones: number): string => `55009${String(phones + 1).padStart(8, '0')}`;

/** Hides any whole Brazilian number left in a text: `+55 00 •••• 0001`. */
export const maskNumbers = (text: string): string =>
  text.replace(/(?<![\w-])55(\d{2})\d{4,5}(\d{4})(?![\w-])/g, '+55 $1 •••• $2');

/** The tap a button of a received message stands for, or the address of a link button. */
export function buttonAction(message: SimulatedMessage, button: SimulatedButton, phoneId: string):
  { href: string } | { inbound: SimulatedInbound } {
  if (/^https?:\/\//i.test(button.id)) return { href: button.id };
  return {
    inbound: {
      phoneId,
      // A message with more than three choices can only be a list.
      kind: message.buttons.length > 3 ? 'list_reply' : 'button_reply',
      text: button.title,
      buttonId: button.id,
      replyToId: message.id,
    },
  };
}

const STATUS_WORDS: Record<string, string> = {
  sent: msg('Sent'),
  delivered: msg('Delivered'),
  read: msg('Read by the phone'),
  failed: msg('Failed'),
};

export function statusWord(status: string): string {
  return t(STATUS_WORDS[status] ?? status);
}

const STATUS_MARKS: Record<string, string> = { sent: '✓', delivered: '✓✓', read: '✓✓', failed: '✕' };

export const statusMark = (status: string): string => STATUS_MARKS[status] ?? '';

export function resultLabel(result: string): string {
  if (result === 'accepted') return t('accepted');
  if (result === 'rejected_signature') return t('refused: wrong signature');
  if (result.startsWith('refused:')) return t('refused by Meta (code {code})', { code: result.slice('refused:'.length) });
  return t('refused (HTTP {code})', { code: result.replace('http_', '') });
}

/* eslint-disable @typescript-eslint/no-explicit-any -- the payload is Meta's JSON, read defensively */
/** What a step of the timeline was, in one sentence. */
export function stepSummary(step: SimulatorStep): string {
  let body: any;
  try {
    body = JSON.parse(step.payload);
  } catch {
    return step.direction === 'in' ? t('Received by Lari') : t('Sent by Lari');
  }
  if (step.direction === 'out') {
    const text = body?.text?.body ?? body?.interactive?.body?.text ?? body?.template?.name ?? body?.type ?? '';
    return t('Lari sends: {text}', { text: maskNumbers(String(text)) });
  }
  const value = body?.entry?.[0]?.changes?.[0]?.value;
  const status = value?.statuses?.[0]?.status;
  if (status) return t('Meta reports: {status}', { status: statusWord(String(status)) });
  const message = value?.messages?.[0];
  const text = message?.text?.body ?? message?.interactive?.button_reply?.title
    ?? message?.interactive?.list_reply?.title ?? message?.button?.text ?? message?.reaction?.emoji ?? message?.type ?? '';
  return t('Phone sends: {text}', { text: maskNumbers(String(text)) });
}
/* eslint-enable @typescript-eslint/no-explicit-any */

/** Whether the same body had already been accepted: Lari drops it by its message id. */
export const isRepeat = (steps: SimulatorStep[], index: number): boolean =>
  steps[index].direction === 'in'
  && steps.slice(0, index).some((earlier) => earlier.direction === 'in' && earlier.payload === steps[index].payload);
