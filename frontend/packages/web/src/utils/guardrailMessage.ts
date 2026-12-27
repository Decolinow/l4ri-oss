import { t } from '../i18n';
/** What the chat says when the host refuses a message with `guardrail_blocked`, in the person's language. */
const texts = {
  en: {
    lead: 'Your message was not sent: a safety check stopped it',
    tail: 'Change the message and send it again.',
    reasons: {
      secret: 'it looks like it contains a password or access key',
      pii: 'it looks like it contains personal data',
      injection: 'it looks like an attempt to change the assistant’s instructions',
      deny: 'it uses a blocked term',
      harm: 'it asks for something harmful',
      size: 'it is too long',
      check: 'the check could not be completed',
    },
  },
  pt: {
    lead: 'Sua mensagem não foi enviada: uma verificação de segurança a barrou',
    tail: 'Mude a mensagem e envie de novo.',
    reasons: {
      secret: 'parece conter uma senha ou chave de acesso',
      pii: 'parece conter dados pessoais',
      injection: 'parece uma tentativa de mudar as instruções do assistente',
      deny: 'usa um termo bloqueado',
      harm: 'pede algo que pode causar dano',
      size: 'está longa demais',
      check: 'a verificação não pôde ser concluída',
    },
  },
} as const;

type Reason = keyof (typeof texts)['en']['reasons'];

function reasonOf(code: string): Reason | null {
  if (code.startsWith('secret.')) return 'secret';
  if (code.startsWith('pii.')) return 'pii';
  if (/(injection|jailbreak|disclosure)/.test(code)) return 'injection';
  if (code.startsWith('deny.')) return 'deny';
  if (/harm/.test(code)) return 'harm';
  if (code === 'content.too_large') return 'size';
  if (code.startsWith('layer.')) return 'check';
  return null;
}

// " (reason; reason)", or nothing when no code is known.
function reasonTexts(codes: readonly string[], locale: string): string {
  const text = locale.toLowerCase().startsWith('pt') ? texts.pt : texts.en;
  const reasons = [...new Set(codes.map(reasonOf).filter((reason): reason is Reason => reason !== null))]
    .map((reason) => text.reasons[reason]);
  return reasons.length ? ` (${reasons.join('; ')})` : '';
}

export function guardrailBlockedMessage(codes: readonly string[] | undefined, locale: string): string {
  const text = locale.toLowerCase().startsWith('pt') ? texts.pt : texts.en;
  return `${text.lead}${reasonTexts(codes ?? [], locale)}. ${text.tail}`;
}

const chat = {
  en: { checking: 'Checking the answer before showing it.', answer: 'This answer was withheld by a safety check', message: 'Your message was stopped by a safety check' },
  pt: { checking: 'Verificando a resposta antes de mostrar.', answer: 'Esta resposta foi retida por uma verificação de segurança', message: 'Sua mensagem foi barrada por uma verificação de segurança' },
} as const;

const WITHHELD = /(This answer|The message) was withheld by a guardrail \(([^)]*)\)\./g;

/** "Your <thing> is ready. It …review…": what a host writes into a conversation when a background job ends. */
const READY_NOTICE = /^Your [a-z ]+ is ready\. It [^.]*review[^.]*\./;

/** The notice in the person's language when the product registered it; anything a host added after it stays. */
function readyNoticeText(content: string): string {
  const notice = READY_NOTICE.exec(content);
  return notice ? t(notice[0]) + content.slice(notice[0].length) : content;
}

/**
 * The safety-check sentences the host writes into a run, in the person's language: the "checking" status and the notice that takes
 * the place of a withheld answer. Any other text comes back as it is.
 */
export function guardrailChatText(content: string, locale: string): string {
  const text = locale.toLowerCase().startsWith('pt') ? chat.pt : chat.en;
  if (content === chat.en.checking) return text.checking;
  content = readyNoticeText(content);
  return content.replace(WITHHELD, (_, subject: string, codes: string) => {
    const reasons = reasonTexts(codes.split(',').map((code) => code.trim()), locale);
    return `${subject === 'This answer' ? text.answer : text.message}${reasons}.`;
  });
}
