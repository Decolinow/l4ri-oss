import React from 'react';
import { fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import axe from 'axe-core';
import { describe, expect, it, vi } from 'vitest';
import { UserQuestionCard } from '../../../../dist/features/chat/UserQuestionCard.js';
import type { UserQuestionState } from '../../../../dist/types/index.js';
import { declarations } from '../../design-system/theme/cssRules';
import { questions } from './userQuestionFixtures';

const state = (overrides: Partial<UserQuestionState> = {}): UserQuestionState => ({
  toolCallId: 'ask-1',
  runId: 'run-1',
  questions,
  askedSequence: 2,
  status: 'pending',
  ...overrides,
});

const renderCard = (overrides: Partial<UserQuestionState> = {}, onRespond = vi.fn().mockResolvedValue(undefined)) => {
  const view = render(<UserQuestionCard question={state(overrides)} onRespond={onRespond} />);
  return { ...view, onRespond };
};

const send = () => screen.getByRole('button', { name: 'Send answers' }) as HTMLButtonElement;

describe('UserQuestionCard', () => {
  it('puts the cursor in the text box when Other is chosen', () => {
    renderCard();

    const format = screen.getByRole('group', { name: /Which format should the video use\?/ });
    fireEvent.click(within(format).getByRole('radio', { name: 'Other' }));

    expect(within(format).getByRole('textbox')).toHaveFocus();
  });

  it('puts every question tag above its text, however long the text is', () => {
    const legend = declarations('.question-card__legend');
    expect(legend['flex-direction']).toBe('column');
    expect(legend['align-items']).toBe('flex-start');
    expect(legend['flex-wrap']).toBeUndefined();
  });

  it('names every control and keeps Send disabled until every question is answered', () => {
    renderCard();

    const format = screen.getByRole('group', { name: /Which format should the video use\?/ });
    expect(within(format).getByRole('radio', { name: '9:16 (Recommended)' }))
      .toHaveAccessibleDescription('Vertical, for Reels and Shorts.');
    expect(send().disabled).toBe(true);
    fireEvent.click(within(format).getByRole('radio', { name: '16:9' }));
    expect(send().disabled).toBe(true);
    fireEvent.click(screen.getByRole('checkbox', { name: 'Music' }));
    expect(send().disabled).toBe(false);
  });

  it('sends one choice for a single question and several for a multi-select one, in option order', async () => {
    const { onRespond } = renderCard();

    fireEvent.click(screen.getByRole('radio', { name: '9:16 (Recommended)' }));
    fireEvent.click(screen.getByRole('radio', { name: '16:9' }));
    fireEvent.click(screen.getByRole('checkbox', { name: 'Music' }));
    fireEvent.click(screen.getByRole('checkbox', { name: 'Captions' }));
    fireEvent.click(send());

    await waitFor(() => expect(onRespond).toHaveBeenCalledWith([
      { selected: ['16:9'], other: null },
      { selected: ['Captions', 'Music'], other: null },
    ]));
  });

  it('asks for the text of Other, which replaces a single choice and adds to a multi-select one', async () => {
    const { onRespond } = renderCard();
    const [formatOther, extrasOther] = [
      screen.getAllByRole('radio', { name: 'Other' })[0],
      screen.getByRole('checkbox', { name: 'Other' }),
    ];

    fireEvent.click(screen.getByRole('radio', { name: '16:9' }));
    fireEvent.click(formatOther);
    fireEvent.click(screen.getByRole('checkbox', { name: 'Captions' }));
    fireEvent.click(extrasOther);
    expect(send().disabled).toBe(true);
    fireEvent.change(screen.getByLabelText('Other answer: Which format should the video use?'), { target: { value: '  square  ' } });
    expect(send().disabled).toBe(true);
    fireEvent.change(screen.getByLabelText('Other answer: Which extras do you want?'), { target: { value: 'a logo' } });
    fireEvent.click(send());

    await waitFor(() => expect(onRespond).toHaveBeenCalledWith([
      { selected: [], other: 'square' },
      { selected: ['Captions'], other: 'a logo' },
    ]));
  });

  it('can be answered with the keyboard', async () => {
    const { onRespond } = renderCard({ questions: [questions[1]] });

    userEvent.tab();
    expect(document.activeElement).toBe(screen.getByRole('checkbox', { name: 'Captions' }));
    userEvent.keyboard(' ');
    userEvent.tab();
    userEvent.tab();
    userEvent.tab();
    expect(document.activeElement).toBe(screen.getByRole('button', { name: 'Skip' }));
    userEvent.tab();
    expect(document.activeElement).toBe(send());
    userEvent.keyboard('{enter}');

    await waitFor(() => expect(onRespond).toHaveBeenCalledWith([{ selected: ['Captions'], other: null }]));
  });

  it('skips without any answer', async () => {
    const { onRespond } = renderCard();

    fireEvent.click(screen.getByRole('button', { name: 'Skip' }));

    await waitFor(() => expect(onRespond).toHaveBeenCalledWith(null));
  });

  it('keeps the card open with the reason when the answer is refused', async () => {
    renderCard({}, vi.fn().mockRejectedValue(new Error('This question is no longer waiting for an answer.')));

    fireEvent.click(screen.getByRole('button', { name: 'Skip' }));

    expect(await screen.findByRole('alert')).toHaveTextContent('no longer waiting');
    expect((screen.getByRole('button', { name: 'Skip' }) as HTMLButtonElement).disabled).toBe(false);
  });

  it('shows what was chosen, as plain text, once answered', () => {
    const { container } = renderCard({
      status: 'answered',
      answers: [{ selected: ['16:9'], other: null }, { selected: ['Music'], other: '<b>a logo</b> https://example.test' }],
    });

    expect(screen.getByText('Answered')).toBeInTheDocument();
    expect(screen.getByText('16:9')).toBeInTheDocument();
    expect(screen.getByText('Other: <b>a logo</b> https://example.test')).toBeInTheDocument();
    expect(container.querySelector('b, a, input, button')).toBeNull();
  });

  it.each([
    ['dismissed', 'No answer was sent.'],
    ['expired', 'The time to answer ran out.'],
    ['closed', 'The run ended before an answer.'],
  ] as const)('shows a %s question without a form', (status, note) => {
    renderCard({ status });

    expect(screen.getByText(note)).toBeInTheDocument();
    expect(screen.queryByRole('button')).toBeNull();
  });

  it('treats a question past its deadline as expired', () => {
    renderCard({ expiresAt: '2000-01-01T00:00:00Z' });

    expect(screen.getByText('The time to answer ran out.')).toBeInTheDocument();
    expect(screen.queryByRole('button')).toBeNull();
  });

  it('shows the preview of the focused option as plain text and describes the option with it', async () => {
    const { container } = renderCard({
      questions: [{
        header: 'Layout',
        question: 'Which layout?',
        multiSelect: false,
        options: [{ label: 'Wide', preview: '| <b>A</b> |' }, { label: 'Tall', preview: '  B' }],
      }],
    });

    const wide = screen.getByLabelText('Preview of Wide');
    expect(wide).toBeVisible();
    expect(wide.textContent).toBe('| <b>A</b> |');
    expect(container.querySelector('b')).toBeNull();
    expect(screen.getByRole('radio', { name: 'Tall' })).toHaveAccessibleDescription('B');

    fireEvent.focus(screen.getByRole('radio', { name: 'Tall' }));
    expect(screen.getByLabelText('Preview of Tall')).toBeVisible();
    expect(wide).not.toBeVisible();

    const result = await axe.run(container, { rules: { 'color-contrast': { enabled: false } } });
    expect(result.violations).toEqual([]);
  });

  it('has no accessibility violations', async () => {
    const { container } = renderCard();
    fireEvent.click(screen.getByRole('checkbox', { name: 'Other' }));

    const result = await axe.run(container, { rules: { 'color-contrast': { enabled: false } } });

    expect(result.violations).toEqual([]);
  });
});
