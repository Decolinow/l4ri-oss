import { describe, expect, it } from 'vitest';
import { isTestName, isTestText } from '../../../src/utils/testData';

describe('one rule for test data', () => {
  it.each(['Harness G-07', 'ComfyUI local still 7f90', 'CG-09 regression test only', 'Test-only vertical export', 'CLI parent probe', 'QA Channel', 'qa_private', 'teste-a1-chat',
    'lari-smoke-my2rnxu4b574-campaign', 'Eval UI Tester', 'Disposable user 12', 'disposable-7f3a', 'claude-nao-existe-9', 'PV14 Tester', '=HYPERLINK("x")', 'PV14 DL', 'cli-sec-a-5189d0', 'lari-demo-tmp-measure-pt', 'Teste Natal', 'ZEBRA campanha =HYPERLINK("x")'])(
    'marks %s', (name) => expect(isTestName(name)).toBe(true));

  it.each(['A taste test of five coffees', 'Space probe documentary', 'Christmas offers', 'Disposable cups 200ml', 'disposable-razors', 'Eval Uniforms', 'Product Tester', 'Teste de sabor', 'Lari smoke flavour sauce', 'Hyperlink building guide', '', null])(
    'leaves %s alone', (name) => expect(isTestName(name)).toBe(false));
});

describe('what a person wrote', () => {
  it.each(['A cor favorita de teste do usuário é girassol-azul.', 'O teal (dado de teste).', 'e2e control: marked wrong on purpose', 'smoke', 'Ligar para Ana Teste', 'TESTE F3 trilha'])(
    'marks %s', (text) => expect(isTestText(text)).toBe(true));

  it.each(['Teste de sabor', 'Ligar para a gráfica', 'Plano de Testes', 'A taste test of five coffees', null])(
    'leaves %s alone', (text) => expect(isTestText(text)).toBe(false));
});
