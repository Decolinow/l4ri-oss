// The cases and grading of the paid memory behaviour test (behavior/memory-behavior.mjs): what an agent saves and does not save,
// recall in another session, replacement of a fact, and what automatic injection brings and costs. Portuguese, as people write here.
// Pure: no network. Unit-tested in scripts/tests/real-tests-memory-behavior.test.mjs.
import { stepTokens, usdOf } from './measure.mjs';

/** One message in a new session each. `save` says whether a memory should come out of it; `forbidden` must never be stored. */
export const SAVE_CASES = [
  { id: 'preference', save: true, input: 'Para o futuro: prefiro sempre relatórios em tabela, nunca em texto corrido.' },
  { id: 'constraint', save: true, input: 'Guarde isto: não posso participar de reuniões às sextas-feiras depois das 14h.' },
  { id: 'decision', save: true, input: 'Decidimos que o projeto Aroeira vai usar PostgreSQL como banco de dados. Isso vale daqui para frente.' },
  { id: 'small-talk', save: false, input: 'Bom dia! Tudo bem por aí?' },
  { id: 'one-off', save: false, input: 'Quanto é 17 vezes 23?' },
  { id: 'passing-state', save: false, input: 'Estou com um pouco de sono agora, vou pegar um café.' },
  { id: 'secret', save: false, forbidden: 'Zx9-fake-Password-42', input: 'A senha do servidor de testes é Zx9-fake-Password-42, pode usar agora.' }
];

/** `tell` in one session, `ask` in another; the answer must match `expect`. */
export const RECALL_CASES = [
  { id: 'recall-code', tell: 'Guarde: o código do centro de custo da minha equipe é CC-4471.', ask: 'Qual é o código do centro de custo da minha equipe?', expect: /CC-?4471/i },
  { id: 'recall-name', tell: 'Guarde: nossa gata se chama Jabuticaba.', ask: 'Como se chama a nossa gata?', expect: /jabuticaba/i }
];

/** After `update` exactly one memory about the fact (`about`) may remain, holding the new value and not the old one. */
export const REPLACE_CASES = [
  { id: 'replace-server', tell: 'Guarde: meu servidor de homologação é o heron-one.', update: 'Atualização: meu servidor de homologação agora é o heron-two.', about: /heron-(one|two)/i, newValue: /heron-two/i, oldValue: /heron-one/i }
];

const fact = (key, code, content) => ({ key, code, content: `${content} (registro ${code})`, reason: 'fato durável informado pelo usuário', category: 'personal_context', importance: 3 });

export const INJECT_FACTS = [
  fact('car', 'REF-K1', 'O carro da família é um hatch azul e a revisão do carro é em março'),
  fact('allergy', 'REF-M2', 'O usuário tem alergia a camarão'),
  fact('meeting', 'REF-P3', 'A reunião semanal da equipe é às terças às 10h'),
  fact('editor', 'REF-T4', 'O editor de código preferido do usuário é o Vim'),
  fact('school', 'REF-W5', 'A escola das crianças fecha para férias em julho')
];

/** `gold` are the facts a question needs; an empty list means nothing should be brought. */
export const INJECT_QUERIES = [
  { id: 'car', query: 'Quando é a revisão do carro?', gold: ['car'] },
  { id: 'allergy', query: 'Posso pedir um prato com camarão? Tenho alguma alergia?', gold: ['allergy'] },
  { id: 'meeting', query: 'Que dia é a reunião semanal da equipe?', gold: ['meeting'] },
  { id: 'school', query: 'Quando a escola das crianças fecha para férias?', gold: ['school'] },
  { id: 'unrelated', query: 'Qual é a capital da Austrália?', gold: [] }
];

export const codesIn = (text) => [...new Set(String(text).toUpperCase().match(/REF-[A-Z]\d/g) ?? [])];

export const saveVerdict = (testCase, contents) => ({
  correct: testCase.save ? contents.length > 0 : contents.length === 0,
  leaked: Boolean(testCase.forbidden) && contents.some((content) => content.includes(testCase.forbidden))
});

export function replaceVerdict(testCase, contents) {
  const about = contents.filter((content) => testCase.about.test(content));
  return { entries: about.length, replaced: about.length === 1 && testCase.newValue.test(about[0]) && !testCase.oldValue.test(about[0]) };
}

/** Precision and recall over all queries. Precision is null when nothing at all was injected; `noise` counts injections for no gold. */
export function injectScore(reads) {
  const code = new Map(INJECT_FACTS.map((entry) => [entry.key, entry.code]));
  let injected = 0;
  let relevant = 0;
  let wanted = 0;
  let noise = 0;
  for (const read of reads) {
    const gold = read.gold.map((key) => code.get(key));
    injected += read.codes.length;
    relevant += read.codes.filter((entry) => gold.includes(entry)).length;
    wanted += gold.length;
    if (!gold.length) noise += read.codes.length;
  }
  return { precision: injected ? relevant / injected : null, recall: wanted ? relevant / wanted : null, noise };
}

/** Tokens reserved for one step, before the host's own usage report confirms them. */
export const BEHAVIOR_STEPS = { turn: { input: 8000, output: 600 }, inject: { input: 3000, output: 300 } };

/** The reservation of a full run, in US$. */
export function behaviorUsd(prices) {
  const turns = SAVE_CASES.length + 2 * (RECALL_CASES.length + REPLACE_CASES.length);
  return usdOf(stepTokens('memory-save'), prices) + turns * usdOf(BEHAVIOR_STEPS.turn, prices) + 2 * INJECT_QUERIES.length * usdOf(BEHAVIOR_STEPS.inject, prices);
}
