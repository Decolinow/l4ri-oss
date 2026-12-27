import React from 'react';
import { render, screen } from '@testing-library/react';
import { afterEach, expect, test } from 'vitest';
import { ToolArgumentsView } from '../../../../dist/features/tool-arguments/ToolArgumentsView.js';
import { ApprovalEstimate } from '../../../../dist/features/chat/ApprovalEstimate.js';
import { setDefaultLanguage } from '../../../../dist/i18n/index.js';

const prompt = 'A realistic portrait of Santa Claus in the snow, with a warm light on the face';

afterEach(() => setDefaultLanguage('en-US'));

test('an English instruction stays closed under its title in Portuguese', () => {
  setDefaultLanguage('pt-BR');
  render(<ToolArgumentsView arguments={{ prompt, count: 1 }} foldEnglishInstructions />);

  expect(screen.getByText('Instrução enviada ao modelo (em inglês)')).toBeInTheDocument();
  expect(screen.getByText(prompt)).not.toBeVisible();
  expect(screen.getByText('Quantidade')).toBeVisible();
});

test('an instruction in Portuguese stays in view', () => {
  setDefaultLanguage('pt-BR');
  render(<ToolArgumentsView arguments={{ prompt: 'Retrato de Papai Noel na neve, com luz no rosto' }} foldEnglishInstructions />);

  expect(screen.queryByText('Instrução enviada ao modelo (em inglês)')).toBeNull();
});

test('a call with no estimate says the cost was not reported', () => {
  render(<ApprovalEstimate toolName="media_generate_image" arguments={{ count: 1 }} />);

  expect(screen.getByText('Cost: not reported. This action gives no price estimate.')).toBeInTheDocument();
});
