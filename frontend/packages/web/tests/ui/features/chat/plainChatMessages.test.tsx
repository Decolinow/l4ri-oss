import React from 'react';
import { cleanup, render, screen } from '@testing-library/react';
import { afterEach, describe, expect, test } from 'vitest';
import { ToolArgumentsView } from '../../../../dist/features/tool-arguments/ToolArgumentsView.js';
import { refusalReason, uploadFailureMessage } from '../../../../dist/features/chat/uploadRefusal.js';
import { resetPreferences, updatePreferences } from '../../../../dist/app/preferences/userPreferences.js';
import { UserQuestionCard } from '../../../../dist/features/chat/UserQuestionCard.js';

afterEach(() => { cleanup(); resetPreferences(); });

describe('plain chat messages', () => {
  test('a cut line of raw arguments is not shown as the content', () => {
    render(<ToolArgumentsView arguments={null} summary="kind=People, csv=nome;email…" />);

    expect(screen.getByText('The full content is not available here')).toBeInTheDocument();
    expect(screen.getByText('This tool does not share its content for review. If you are not sure, reject it.')).toBeInTheDocument();
  });

  test.each([
    { code: 'document_type_unsupported', message: "Files of type '.zip' cannot be read." },
    { message: "No parser registered for extension '.zip'." },
  ])('an unreadable file type is said in Portuguese (%o)', async (body) => {
    updatePreferences({ language: 'pt-BR' });
    const reason = await refusalReason(new Response(JSON.stringify(body), { status: 400 }));

    expect(uploadFailureMessage('fotos.zip', reason))
      .toBe('Não foi possível anexar fotos.zip: esse tipo de arquivo não pode ser lido. Envie um PDF, Word, Excel, PowerPoint, texto, Markdown ou HTML.');
  });

  test('the recommended mark is shown in Portuguese and the answer keeps the label', () => {
    render(<UserQuestionCard
      onRespond={async () => undefined}
      question={{
        runId: 'r1', toolCallId: 'c1', status: 'pending', askedSequence: 1,
        questions: [{ header: 'Marca', question: 'Qual a opção?', multiSelect: false, options: [{ label: 'Aurora (Recommended)' }, { label: 'Outra' }] }],
      }}
    />);

    expect(screen.getByText('Aurora (Recomendado)')).toBeInTheDocument();
  });
});
