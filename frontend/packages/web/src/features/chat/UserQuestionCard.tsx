import React, { useEffect, useId, useRef, useState } from 'react';
import { MessageCircleQuestion } from 'lucide-react';
import { LariStatusTag } from '../../design-system/components/LariStatusTag';
import type { UserQuestion, UserQuestionAnswer, UserQuestionState, UserQuestionStatus } from '../../types/chat';
import { isQuestionOpen, OTHER_ANSWER_MAX_LENGTH } from './userQuestions';
import { t, msg, getLanguage } from '../../i18n';
import { agentDisplayName } from '../../utils/agentName';
import { readableDates } from '../../utils/isoDates';

interface Draft {
  selected: string[];
  other: boolean;
  text: string;
}

const EMPTY_DRAFT: Draft = { selected: [], other: false, text: '' };

/** A checked Other needs its text; otherwise one chosen option is enough. */
const isDraftComplete = (draft: Draft): boolean => (draft.other ? draft.text.trim() !== '' : draft.selected.length > 0);

const toAnswer = (question: UserQuestion, draft: Draft): UserQuestionAnswer => ({
  selected: question.options.map((option) => option.label).filter((label) => draft.selected.includes(label)),
  other: draft.other ? draft.text.trim() : null,
});

const STATUS_LABELS: Readonly<Record<UserQuestionStatus, string>> = {
  pending: msg('Waiting for your answer'),
  answered: msg('Answered'),
  dismissed: msg('Skipped'),
  expired: msg('Expired'),
  closed: msg('Closed'),
};

const STATUS_NOTES: Partial<Record<UserQuestionStatus, string>> = {
  dismissed: msg('No answer was sent.'),
  expired: msg('The time to answer ran out.'),
  closed: msg('The run ended before an answer.'),
};

/** The longest delay a browser timer accepts. */
const MAX_TIMER_DELAY = 2_147_483_647;

/** All question and option text comes from a model, so it is only ever rendered as plain text. */
export function UserQuestionCard({ question, onRespond }: {
  question: UserQuestionState;
  /** `null` skips the question. A rejected promise leaves the card open with the error. */
  onRespond: (answers: UserQuestionAnswer[] | null) => Promise<void>;
}) {
  const id = useId();
  const [drafts, setDrafts] = useState<Record<number, Draft>>({});
  const [submitting, setSubmitting] = useState<'answer' | 'skip' | null>(null);
  const [error, setError] = useState<string | null>(null);
  // The option whose preview is shown, by question: the last one focused or chosen.
  const [previewed, setPreviewed] = useState<Record<number, number>>({});
  const [, setExpiryTick] = useState(0);
  const titleRef = useRef<HTMLHeadingElement>(null);
  const respondedRef = useRef(false);

  // A model writes the mark of the recommended option in English even in a Portuguese question. Only what is shown
  // changes: the answer keeps the label as the model wrote it.
  const portuguese = getLanguage() === 'pt-BR' || question.questions.some((entry) => /[ãõ]/i.test(entry.question));
  const shownLabel = (label: string) => readableDates(portuguese ? label.replace(/\(recommended\)/i, '(Recomendado)') : label);
  const open = isQuestionOpen(question);
  const status: UserQuestionStatus = !open && question.status === 'pending' ? 'expired' : question.status;

  useEffect(() => {
    if (!open || !question.expiresAt) return undefined;
    const delay = Date.parse(question.expiresAt) - Date.now();
    if (!Number.isFinite(delay)) return undefined;
    const timer = window.setTimeout(() => setExpiryTick((tick) => tick + 1), Math.min(delay + 50, MAX_TIMER_DELAY));
    return () => window.clearTimeout(timer);
  }, [open, question.expiresAt]);

  // The form goes away once the answer is recorded: the focus stays on the card instead of falling back to the page.
  useEffect(() => {
    if (!open && respondedRef.current) {
      respondedRef.current = false;
      titleRef.current?.focus();
    }
  }, [open]);

  const draftOf = (index: number) => drafts[index] ?? EMPTY_DRAFT;
  const complete = question.questions.every((_, index) => isDraftComplete(draftOf(index)));
  const update = (index: number, change: (draft: Draft) => Draft) => {
    setDrafts((current) => ({ ...current, [index]: change(current[index] ?? EMPTY_DRAFT) }));
  };

  const respond = async (answers: UserQuestionAnswer[] | null) => {
    if (submitting) return;
    setSubmitting(answers ? 'answer' : 'skip');
    setError(null);
    respondedRef.current = true;
    try {
      await onRespond(answers);
    } catch (responseError) {
      respondedRef.current = false;
      setError(responseError instanceof Error ? responseError.message : t('Could not send your answer.'));
    } finally {
      setSubmitting(null);
    }
  };

  const submit = (event: React.FormEvent) => {
    event.preventDefault();
    if (complete) void respond(question.questions.map((entry, index) => toAnswer(entry, draftOf(index))));
  };

  const title = question.questions.length === 1 ? t('A question for you') : t('Questions for you');

  return (
    <section className="question-card" data-status={status} aria-labelledby={`${id}-title`}>
      <div className="question-card__head">
        <MessageCircleQuestion size={18} aria-hidden="true" />
        <div className="question-card__heading">
          <h3 className="question-card__title" id={`${id}-title`} ref={titleRef} tabIndex={-1}>{title}</h3>
          {question.agentName && <span className="question-card__agent">{t('Asked by {agent}', { agent: agentDisplayName(question.agentName) })}</span>}
        </div>
        <LariStatusTag status={status} labels={{ [status]: t(STATUS_LABELS[status]) }} tone={status === 'pending' ? 'warning' : status === 'answered' ? 'success' : 'neutral'} />
      </div>

      {open ? (
        <form className="question-card__form" onSubmit={submit}>
          {question.questions.map((entry, index) => {
            const draft = draftOf(index);
            const type = entry.multiSelect ? 'checkbox' : 'radio';
            const name = `${id}-question-${index}`;
            const hasPreview = entry.options.some((option) => option.preview);
            const shownPreview = previewed[index] ?? entry.options.findIndex((option) => option.preview);
            const showPreview = (optionIndex: number) => setPreviewed((current) => ({ ...current, [index]: optionIndex }));
            return (
              <fieldset className="question-card__question" key={index} disabled={!!submitting}>
                <legend className="question-card__legend">
                  <span className="question-card__chip">{entry.header}</span>
                  <span className="question-card__text">{readableDates(entry.question)}</span>
                </legend>
                {entry.multiSelect && <p className="question-card__hint">{t('Choose one or more.')}</p>}
                <div className={hasPreview ? 'question-card__choices question-card__choices--preview' : 'question-card__choices'}>
                  <div className="question-card__options">
                    {entry.options.map((option, optionIndex) => (
                      <label className="question-card__option" key={option.label}>
                        <input
                          type={type}
                          name={name}
                          checked={draft.selected.includes(option.label)}
                          aria-labelledby={`${name}-${optionIndex}-label`}
                          aria-describedby={[
                            option.description && `${name}-${optionIndex}-description`,
                            option.preview && `${name}-${optionIndex}-preview`,
                          ].filter(Boolean).join(' ') || undefined}
                          onFocus={() => showPreview(optionIndex)}
                          onChange={(event) => {
                            const { checked } = event.target;
                            showPreview(optionIndex);
                            update(index, (current) => (entry.multiSelect
                              ? { ...current, selected: checked ? [...current.selected, option.label] : current.selected.filter((label) => label !== option.label) }
                              : { ...current, selected: [option.label], other: false }));
                          }}
                        />
                        <span className="question-card__option-copy">
                          <span className="question-card__option-label" id={`${name}-${optionIndex}-label`}>{shownLabel(option.label)}</span>
                          {option.description && <span className="question-card__option-description" id={`${name}-${optionIndex}-description`}>{readableDates(option.description)}</span>}
                        </span>
                      </label>
                    ))}
                    <label className="question-card__option">
                      <input
                        type={type}
                        name={name}
                        checked={draft.other}
                        onChange={(event) => {
                          const { checked } = event.target;
                          update(index, (current) => (entry.multiSelect ? { ...current, other: checked } : { ...current, selected: [], other: true }));
                        }}
                      />
                      <span className="question-card__option-copy">
                        <span className="question-card__option-label">{t('Other')}</span>
                      </span>
                    </label>
                    {draft.other && (
                      <textarea
                        className="question-card__other"
                        autoFocus
                        aria-label={t('Other answer: {question}', { question: entry.question })}
                        rows={2}
                        maxLength={OTHER_ANSWER_MAX_LENGTH}
                        value={draft.text}
                        onChange={(event) => {
                          const { value } = event.target;
                          update(index, (current) => ({ ...current, text: value }));
                        }}
                      />
                    )}
                  </div>
                  {hasPreview && (
                    <div className="question-card__previews">
                      {entry.options.map((option, optionIndex) => option.preview && (
                        <pre
                          className="question-card__preview"
                          key={option.label}
                          role="group"
                          hidden={optionIndex !== shownPreview}
                          tabIndex={0}
                          aria-label={t('Preview of {option}', { option: shownLabel(option.label) })}
                        >
                          <code id={`${name}-${optionIndex}-preview`}>{option.preview}</code>
                        </pre>
                      ))}
                    </div>
                  )}
                </div>
              </fieldset>
            );
          })}
          {error && <div className="question-card__error" role="alert">{error}</div>}
          <div className="question-card__actions">
            <span className="question-card__note">{t('The run is paused until you answer or skip. A new message also skips it.')}</span>
            <button type="button" className="button button--ghost" disabled={!!submitting} onClick={() => void respond(null)}>
              {submitting === 'skip' ? t('Skipping…') : t('Skip')}
            </button>
            <button type="submit" className="button button--primary" disabled={!!submitting || !complete}>
              {submitting === 'answer' ? t('Sending…') : t('Send answers')}
            </button>
          </div>
        </form>
      ) : (
        <div className="question-card__summary">
          {STATUS_NOTES[status] && <p className="question-card__note">{t(STATUS_NOTES[status]!)}</p>}
          <dl className="question-card__answers">
            {question.questions.map((entry, index) => {
              const answer = status === 'answered' ? question.answers?.[index] : undefined;
              return (
                <div className="question-card__answer" key={index}>
                  <dt className="question-card__legend">
                    <span className="question-card__chip">{entry.header}</span>
                    <span className="question-card__text">{readableDates(entry.question)}</span>
                  </dt>
                  {answer?.selected.map((label) => <dd key={label}>{shownLabel(label)}</dd>)}
                  {answer?.other && <dd>{t('Other: {answer}', { answer: answer.other })}</dd>}
                </div>
              );
            })}
          </dl>
        </div>
      )}
    </section>
  );
}
