import { describe, expect, it } from 'vitest';
import { PT_BR } from './pt-BR';

/**
 * One word for each kind of bound: "teto" is money per period, "limite" an amount or a time of one run,
 * "ritmo" actions per minute.
 */
const OLD = [/limites? (mensal |mensais )?de gasto(?! desta execução)/i, /\borçamento da tarefa\b/i, /\bteto da empresa\b/i];

describe('words for limits', () => {
  it('does not use the old words in the texts about one run or about Alexa', () => {
    const texts = Object.entries(PT_BR as Record<string, unknown>)
      // The budgets screen is about spending and token limits together and keeps its own words.
      .filter(([key]) => /alexa|spending limit|task budget|your organization's limit/i.test(key))
      .map(([, value]) => (typeof value === 'string' ? value : JSON.stringify(value)));

    expect(texts.length).toBeGreaterThan(5);
    expect(texts.filter((text) => OLD.some((word) => word.test(text)))).toEqual([]);
  });
});
