import React from 'react';
import { Alert } from 'antd';
import { LariTechnicalDetails } from '../../design-system/components/LariTechnicalDetails';
import {
  HIDDEN_TEXT,
  TRUNCATION_MARK,
  describeCutPath,
  humanizeLabel,
  isCut,
  isHidden,
  isPlainObject,
  parseStructuredText,
  readToolArguments,
  type ReadToolArguments,
} from './toolArguments';
import './tool-arguments.css';
import { getLanguage, t } from '../../i18n';
import { useLariLocale } from '../../design-system/theme/lariLocaleContext';
import { formatDate } from '../../utils/formatting';
import { readableDates } from '../../utils/isoDates';

const MAX_DEPTH = 8;
/** A date and time with its offset, as a tool sends it; it is read in the workspace time zone, never as raw ISO text. */
const ISO_INSTANT = /^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}(:\d{2}(\.\d+)?)?(Z|[+-]\d{2}:?\d{2})$/;

const ISO_LOCAL = /^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}(:\d{2}(\.\d+)?)?$/;

/** A date with no time, as a tool sends a due date: read as that day wherever the person is. */
const ISO_DATE = /^\d{4}-\d{2}-\d{2}$/;
const AMOUNT_KEY = /amount$/i;

/** 312.4 reads "312,40", with the currency of the same call when it names one. */
function formatAmount(value: number, currency: unknown): string {
  const language = getLanguage();
  if (typeof currency === 'string' && /^[A-Za-z]{3}$/.test(currency)) {
    return new Intl.NumberFormat(language, { style: 'currency', currency: currency.toUpperCase() }).format(value);
  }
  return new Intl.NumberFormat(language, { minimumFractionDigits: 2, maximumFractionDigits: 8 }).format(value);
}

const readable = (key: string, value: unknown, record: Record<string, unknown>): unknown =>
  typeof value === 'number' && AMOUNT_KEY.test(key) ? formatAmount(value, record.currency) : value;

/** A text in full: what a person approves is never clamped or folded away. */
const TextValue = ({ text }: { text: string }) => <p className="lari-tool-args__text">{text}</p>;

const CutNote = () => <span className="lari-tool-args__cut-note">{t('The rest is not shown.')}</span>;

/** An object or a list of objects takes the whole width under its label: nesting it beside the label leaves no room for the values. */
function fieldClass(value: unknown): string {
  const data = typeof value === 'string' ? parseStructuredText(value) ?? value : value;
  const nested = isPlainObject(data) || (Array.isArray(data) && data.some((item) => typeof item === 'object' && item !== null));
  return nested ? 'lari-tool-args__field lari-tool-args__field--nested' : 'lari-tool-args__field';
}

function Fields({ record, depth }: { record: Record<string, unknown>; depth: number }) {
  const entries = Object.entries(record).filter(([, value]) => value !== '' && value !== null && value !== undefined);
  return (
    <dl className="lari-tool-args__fields">
      {entries.map(([key, value]) => (
        <div key={key} className={fieldClass(value)}>
          <dt>{humanizeLabel(key)}</dt>
          <dd><ArgumentValue value={readable(key, value, record)} label={humanizeLabel(key)} depth={depth + 1} /></dd>
        </div>
      ))}
    </dl>
  );
}

/** One argument value as a person reads it: text in full, a list as bullets or small cards, an object as label/value rows. */
export function ArgumentValue({ value, label = t('text'), depth = 0 }: { value: unknown; label?: string; depth?: number }) {
  const { timeZone } = useLariLocale();
  if (value === null || value === undefined || value === '') return <span className="lari-tool-args__empty">—</span>;
  if (isHidden(value)) return <span className="lari-tool-args__hidden">{t(HIDDEN_TEXT)}</span>;
  if (typeof value === 'boolean') return <span>{value ? t('Yes') : t('No')}</span>;
  if (typeof value === 'number') return <span>{String(value)}</span>;
  if (typeof value === 'string') {
    // A time without an offset is the wall clock as written; the workspace zone must not move it.
    if (ISO_LOCAL.test(value)) return <span>{readableDates(value)}</span>;
    if (ISO_INSTANT.test(value)) return <span>{formatDate(value, getLanguage(), 'datetime', timeZone)}</span>;
    if (ISO_DATE.test(value) && !Number.isNaN(Date.parse(value))) return <span>{new Intl.DateTimeFormat(getLanguage(), { dateStyle: 'medium', timeZone: 'UTC' }).format(new Date(value))}</span>;
    // A list or an object sent as JSON text reads like one, never as braces and quotes.
    const structured = depth < MAX_DEPTH ? parseStructuredText(value) : null;
    if (structured) return <ArgumentValue value={structured} label={label} depth={depth} />;
    if (!value.includes(TRUNCATION_MARK)) return <TextValue text={value} />;
    return (
      <div>
        <TextValue text={value.split(TRUNCATION_MARK).join('…')} />
        <CutNote />
      </div>
    );
  }
  if (depth >= MAX_DEPTH) return <TextValue text={JSON.stringify(value)} />;
  if (Array.isArray(value)) {
    if (value.length === 0) return <span className="lari-tool-args__empty">{t('None')}</span>;
    if (value.every((item) => typeof item !== 'object' || item === null)) {
      return (
        <ul className="lari-tool-args__list">
          {value.map((item, index) => <li key={index}><ArgumentValue value={item} label={t('item')} depth={depth + 1} /></li>)}
        </ul>
      );
    }
    return (
      <ol className="lari-tool-args__cards">
        {value.map((item, index) => (
          <li key={index} className="lari-tool-args__card">
            {isPlainObject(item) ? <Fields record={item} depth={depth + 1} /> : <ArgumentValue value={item} label={t('item')} depth={depth + 1} />}
          </li>
        ))}
      </ol>
    );
  }
  if (isPlainObject(value)) {
    return <div className="lari-tool-args__card"><Fields record={value} depth={depth} /></div>;
  }
  return <span>{String(value)}</span>;
}

const isOpaqueId = (value: unknown): boolean =>
  typeof value === 'string' && /^(?:[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}|(?:[a-z]{2,4}_)?[0-9a-f]{32})$/i.test(value);

const INSTRUCTION_KEY = /(prompt|instruction|instructions)$/i;
const ENGLISH_WORDS = /\b(the|and|with|of|an|is|in|on|for|to)\b/gi;

/** A long instruction whose words are English and that carries no accented letter; a doubtful text stays in view. */
function isEnglishInstruction(key: string, value: unknown): boolean {
  return INSTRUCTION_KEY.test(key) && typeof value === 'string' && !value.includes(TRUNCATION_MARK)
    && !/[\u00C0-\u00FF]/.test(value) && (value.match(ENGLISH_WORDS)?.length ?? 0) >= 2;
}

/** A text value, or each text of a list, under the name the host gives it; a host that throws or names nothing leaves the value as it is. */
function nameValues(key: string, value: unknown, nameValue: ToolArgumentsViewProps['nameValue']): unknown {
  if (!nameValue) return value;
  const name = (text: string) => {
    try {
      return nameValue(key, text) ?? text;
    } catch {
      return text;
    }
  };
  if (typeof value === 'string') return name(value);
  if (Array.isArray(value)) return value.map((item) => (typeof item === 'string' ? name(item) : item));
  return value;
}

export interface ToolArgumentsViewProps {
  /** The arguments, redacted and cut by the runtime. Null or absent: the summary line is shown instead. */
  arguments?: Record<string, unknown> | string | null;
  /** The one-line summary the runtime sends next to the arguments; the fallback when there are none. */
  summary?: string | null;
  /** True when the runtime cut a value to fit. */
  truncated?: boolean;
  /** Paths of the cut values, as the runtime wrote them (`sections[2].instruction`). */
  truncatedFields?: readonly string[] | null;
  /** Gives a readable name to a top-level text value (for example the name of a brand for its id); null or undefined keeps the value. */
  nameValue?: (key: string, value: string) => string | null | undefined;
  /** Names the list for assistive technology (default "What the action will use"). */
  label?: string;
  className?: string;
  /**
   * On a screen in another language, an instruction to a model written in English stays closed under a title that says
   * what it is; the sentence above already tells what the call does.
   */
  foldEnglishInstructions?: boolean;
  /** Shows every value at once: no identifier or technical detail stays closed. For the screens where a person approves the call. */
  expanded?: boolean;
}

/**
 * The content of a tool call that waits for a decision: every argument as a readable row, nested objects and lists as small cards,
 * a long text in full, a hidden value as "Hidden for safety", and a notice when the runtime cut a value to fit. A call that
 * shares no arguments shows its summary line, so an older runtime or a tool that opts out is shown as before.
 */
export function ToolArgumentsView({ arguments: args, summary, truncated, truncatedFields, nameValue, label = t('What the action will use'), className, expanded = false, foldEnglishInstructions = false }: ToolArgumentsViewProps) {
  const read: ReadToolArguments = readToolArguments({ arguments: args, argumentsTruncated: truncated, argumentsTruncatedFields: truncatedFields });
  const values = read.values && Object.keys(read.values).length > 0 ? read.values : null;
  const cut = read.truncated || (values !== null && isCut(values));
  const classes = ['lari-tool-args', className].filter(Boolean).join(' ');
  const named = Object.entries(values ?? {}).map(([key, value]) => [key, nameValues(key, value, nameValue)] as const);
  // An id the host has no name for says nothing to the person deciding: it stays at hand, out of the way.
  const folds = foldEnglishInstructions && !expanded && !getLanguage().startsWith('en');
  const instructions = folds ? named.filter(([key, value]) => isEnglishInstruction(key, value)) : [];
  const rows = (expanded ? named : named.filter(([, value]) => !isOpaqueId(value))).filter((entry) => !instructions.includes(entry));
  const identifiers = expanded ? [] : named.filter(([, value]) => isOpaqueId(value));
  const row = ([key, value]: readonly [string, unknown]) => (
    <div key={key} className={fieldClass(value)}>
      <dt>{humanizeLabel(key)}</dt>
      <dd><ArgumentValue value={readable(key, value, values ?? {})} label={humanizeLabel(key)} /></dd>
    </div>
  );
  return (
    <div className={classes}>
      {cut && (
        <Alert
          type="warning"
          showIcon
          title={t('Part of this content was cut')}
          description={read.cutPaths.length > 0
            ? t('You see the start of it, not all of it. Cut: {fields}.', { fields: read.cutPaths.map(describeCutPath).join('; ') })
            : t('You see the start of it, not all of it. If that is not enough to decide, reject it and ask the agent for a shorter version.')}
        />
      )}
      {values ? (
        <>
          <dl className="lari-tool-args__fields" aria-label={label}>{rows.map(row)}</dl>
          {instructions.length > 0 && (
            <LariTechnicalDetails summary={t('Instruction sent to the model (in English)')}>
              <dl className="lari-tool-args__fields">{instructions.map(row)}</dl>
            </LariTechnicalDetails>
          )}
          {identifiers.length > 0 && (
            <LariTechnicalDetails summary={t('Identifiers')}>
              <dl className="lari-tool-args__fields">{identifiers.map(row)}</dl>
            </LariTechnicalDetails>
          )}
        </>
      ) : summary?.includes('…') ? (
        // A cut line of raw arguments is never shown as if it were the content.
        <>
          <Alert
            type="warning"
            showIcon
            title={t('The full content is not available here')}
            description={t('This tool does not share its content for review. If you are not sure, reject it.')}
          />
          <LariTechnicalDetails summary={t('Technical details')} defaultOpen={expanded}>
            <p className="lari-tool-args__text">{summary}</p>
          </LariTechnicalDetails>
        </>
      ) : summary ? (
        <TextValue text={summary} />
      ) : (
        <span className="lari-tool-args__empty">{t('No arguments')}</span>
      )}
    </div>
  );
}
