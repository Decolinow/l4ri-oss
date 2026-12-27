import { describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen } from '@testing-library/react';
import { readdirSync, readFileSync } from 'node:fs';
import { join } from 'node:path';
import { useState } from 'react';
import { LariLocaleProvider } from '../../../../dist/design-system/theme/LariLocaleProvider.js';
import { LariAmountInput, LariNumberInput } from '../../../../dist/design-system/components/LariNumberInput.js';
import { LariUsdInput } from '../../../../dist/design-system/components/LariUsdInput.js';
import { parseNumberText } from '../../../../dist/utils/decimalInput.js';
import { setUsdToBrlRate } from '../../../../dist/utils/reais.js';

const typeInto = (locale: string, typed: string) => {
  const change = vi.fn();
  const view = render(
    <LariLocaleProvider locale={locale}>
      <LariNumberInput aria-label="amount" onChange={change} />
    </LariLocaleProvider>,
  );
  fireEvent.change(screen.getByRole('spinbutton'), { target: { value: typed } });
  view.unmount();
  return change.mock.calls.at(-1)?.[0];
};

describe('money typed in a number field', () => {
  it.each([
    ['pt-BR', '0,50', 0.5],
    ['pt-BR', '2,50', 2.5],
    ['pt-BR', '1.500', 1500],
    ['pt-BR', '1.500,25', 1500.25],
    ['pt-BR', 'R$ 0,50', 0.5],
    ['pt-BR', '0.50', 0.5],
    ['en-US', '0.50', 0.5],
    ['en-US', '1,500', 1500],
    ['en-US', '0,50', 0.5],
  ])('%s reads "%s" as %d', (locale, typed, expected) => {
    expect(typeInto(locale, typed)).toBe(expected);
  });

  it('hands nothing over for a text that is not a number', () => {
    expect(parseNumberText('1.2.3', 'en-US')).toBe('NaN');
    expect(parseNumberText('1,2,3', 'pt-BR')).toBe('NaN');
    expect(typeInto('pt-BR', 'abc')).toBeUndefined();
  });

  it('shows the separator of the locale', () => {
    render(<LariLocaleProvider locale="pt-BR"><LariNumberInput aria-label="amount" value={0.5} /></LariLocaleProvider>);
    expect(screen.getByRole('spinbutton')).toHaveValue('0,5');
  });

  it('keeps an amount held as text canonical', () => {
    const seen = vi.fn();
    function Field() {
      const [value, setValue] = useState('');
      return <LariAmountInput aria-label="amount" value={value} onValueChange={(next) => { seen(next); setValue(next); }} />;
    }
    render(<LariLocaleProvider locale="pt-BR"><Field /></LariLocaleProvider>);
    fireEvent.change(screen.getByRole('spinbutton'), { target: { value: '1500,25' } });
    expect(seen).toHaveBeenLastCalledWith('1500.25');
  });

  it('a cost limit typed in reais with a comma is not multiplied by a hundred', () => {
    setUsdToBrlRate(5);
    const change = vi.fn();
    try {
      render(<LariLocaleProvider locale="pt-BR"><LariUsdInput aria-label="limit" value={null} onChange={change} /></LariLocaleProvider>);
      fireEvent.change(screen.getByRole('spinbutton'), { target: { value: '0,50' } });
      expect(change).toHaveBeenLastCalledWith(0.1);
    } finally {
      setUsdToBrlRate(null);
    }
  });
});

describe('number fields of the package', () => {
  it('none takes InputNumber straight from antd, whose parser drops a comma', () => {
    const offenders: string[] = [];
    const walk = (folder: string) => {
      for (const entry of readdirSync(folder, { withFileTypes: true })) {
        const path = join(folder, entry.name);
        if (entry.isDirectory()) walk(path);
        else if (entry.name.endsWith('.tsx') && entry.name !== 'LariNumberInput.tsx'
          && /import\s*\{[^}]*\bInputNumber\b(?!Props)[^}]*\}\s*from\s*'antd'/.test(readFileSync(path, 'utf8'))) offenders.push(path);
      }
    };
    walk(join(__dirname, '../../../../src'));
    expect(offenders).toEqual([]);
  });
});
