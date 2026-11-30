import { describe, expect, it, vi } from 'vitest';
import { render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { useState } from 'react';
import { LariLocaleProvider } from '../../../../dist/design-system/theme/LariLocaleProvider.js';
import { LariDecimalInput } from '../../../../dist/design-system/components/LariDecimalInput.js';
import { decimalFormatHint, formatDecimalText, parseDecimal, parseDecimalText } from '../../../../dist/utils/decimalInput.js';

describe('decimal input helpers', () => {
  it('parses and formats with the locale separator', () => {
    expect(parseDecimalText('0,5', 'pt-BR')).toBe('0.5');
    expect(parseDecimalText('0.5', 'en-US')).toBe('0.5');
    expect(parseDecimalText('abc', 'en-US')).toBeNull();
    expect(formatDecimalText('0.5', 'pt-BR')).toBe('0,5');
    expect(formatDecimalText('0.5', 'en-US')).toBe('0.5');
  });
});

describe('decimal parsing by locale', () => {
  it('en-US: "." is the decimal separator and "," groups thousands', () => {
    expect(parseDecimalText('1,500', 'en-US')).toBe('1500');
    expect(parseDecimalText('1,500.25', 'en-US')).toBe('1500.25');
    expect(parseDecimalText('1.5', 'en-US')).toBe('1.5');
    expect(parseDecimalText('.5', 'en-US')).toBe('0.5');
    expect(parseDecimalText('1500', 'en-US')).toBe('1500');
    expect(parseDecimalText('', 'en-US')).toBe('');
    expect(parseDecimalText('  ', 'en-US')).toBe('');
  });

  it('pt-BR: "," is the decimal separator and "." groups thousands, so 1.500 is 1500 and not 1.5', () => {
    expect(parseDecimalText('1.500', 'pt-BR')).toBe('1500');
    expect(parseDecimalText('1.500,25', 'pt-BR')).toBe('1500.25');
    expect(parseDecimalText('1,5', 'pt-BR')).toBe('1.5');
    expect(parseDecimalText('1.234.567,8', 'pt-BR')).toBe('1234567.8');
    expect(parseDecimalText('', 'pt-BR')).toBe('');
  });

  it('rejects an ambiguous or malformed amount instead of guessing', () => {
    expect(parseDecimalText('1,5', 'en-US')).toBeNull();
    expect(parseDecimalText('1.5', 'pt-BR')).toBeNull();
    expect(parseDecimalText('1.2.3', 'en-US')).toBeNull();
    expect(parseDecimalText('1,2,3', 'pt-BR')).toBeNull();
    expect(parseDecimalText('1,50,0', 'en-US')).toBeNull();
    expect(parseDecimalText('0,500', 'en-US')).toBeNull();
    expect(parseDecimalText('12a', 'en-US')).toBeNull();
    expect(parseDecimalText('1,500,', 'en-US')).toBeNull();
  });

  it('a lone or trailing separator is a number in progress, never a value', () => {
    expect(parseDecimal('.', 'en-US').kind).toBe('incomplete');
    expect(parseDecimal('5.', 'en-US').kind).toBe('incomplete');
    expect(parseDecimal(',', 'pt-BR').kind).toBe('incomplete');
    expect(parseDecimal('5,', 'pt-BR').kind).toBe('incomplete');
    expect(parseDecimalText('.', 'en-US')).toBeNull();
    expect(parseDecimalText('5.', 'en-US')).toBeNull();
  });

  it('negative numbers are rejected unless the field allows them', () => {
    expect(parseDecimalText('-5', 'en-US')).toBeNull();
    expect(parseDecimalText('-5', 'en-US', { allowNegative: true })).toBe('-5');
    expect(parseDecimalText('-1.500,5', 'pt-BR', { allowNegative: true })).toBe('-1500.5');
    expect(parseDecimal('-', 'en-US', { allowNegative: true }).kind).toBe('incomplete');
  });

  it('the hint shows the locale separator', () => {
    expect(decimalFormatHint('pt-BR')).toContain('1500,25');
    expect(decimalFormatHint('en-US')).toContain('1500.25');
  });
});

describe('LariDecimalInput', () => {
  it('shows a comma for a comma locale and reports the canonical value', async () => {
    const seen = vi.fn();
    function Harness() {
      const [value, setValue] = useState('0.5');
      return <LariDecimalInput aria-label="Price" value={value} onValueChange={(next) => { seen(next); setValue(next); }} />;
    }
    render(<LariLocaleProvider locale="pt-BR"><Harness /></LariLocaleProvider>);
    const input = screen.getByLabelText('Price') as HTMLInputElement;
    expect(input.value).toBe('0,5');
    await userEvent.clear(input);
    await userEvent.type(input, '1,25');
    expect(input.value).toBe('1,25');
    expect(seen).toHaveBeenLastCalledWith('1.25');
  });

  function Form({ locale }: { locale: string }) {
    const [value, setValue] = useState('');
    const [issue, setIssue] = useState<{ invalid: boolean; message: string | null }>({ invalid: false, message: null });
    return (
      <LariLocaleProvider locale={locale}>
        <LariDecimalInput aria-label="Limit" value={value} onValueChange={setValue} onInvalidChange={setIssue} />
        <output data-testid="value">{`[${value}]`}</output>
        <output data-testid="issue">{`${issue.invalid}|${issue.message ?? ''}`}</output>
      </LariLocaleProvider>
    );
  }

  it('pt-BR: typing 1.500 reports 1500, not 1.5', async () => {
    render(<Form locale="pt-BR" />);
    await userEvent.type(screen.getByLabelText('Limit'), '1.500');
    expect(screen.getByTestId('value')).toHaveTextContent('[1500]');
    expect(screen.getByTestId('issue')).toHaveTextContent('false|');
  });

  it('en-US: typing 1,500 reports 1500', async () => {
    render(<Form locale="en-US" />);
    await userEvent.type(screen.getByLabelText('Limit'), '1,500');
    expect(screen.getByTestId('value')).toHaveTextContent('[1500]');
  });

  it('a lone point blocks without a message while typing and shows the error on blur; the value never becomes "."', async () => {
    render(<Form locale="en-US" />);
    const input = screen.getByLabelText('Limit');
    await userEvent.type(input, '.');
    expect(screen.getByTestId('value')).toHaveTextContent('[]');
    expect(screen.getByTestId('issue')).toHaveTextContent('true|');
    await userEvent.tab();
    expect(screen.getByTestId('issue').textContent).toMatch(/^true\|Enter a number such as 1500/);
    // Fixing the text clears it and reports the number.
    await userEvent.type(input, '5');
    expect(screen.getByTestId('value')).toHaveTextContent('[0.5]');
    expect(screen.getByTestId('issue')).toHaveTextContent('false|');
  });

  it('an ambiguous amount is an error at once and the last good value is not replaced', async () => {
    render(<Form locale="en-US" />);
    const input = screen.getByLabelText('Limit');
    await userEvent.type(input, '12');
    await userEvent.type(input, ',5');
    expect(screen.getByTestId('value')).toHaveTextContent('[12]');
    expect(screen.getByTestId('issue').textContent).toMatch(/^true\|Enter a number/);
    await userEvent.type(input, '00');
    expect(screen.getByTestId('value')).toHaveTextContent('[12500]');
  });

  it('refuses letters while typing and reports an empty field as valid and empty', async () => {
    render(<Form locale="en-US" />);
    const input = screen.getByLabelText('Limit') as HTMLInputElement;
    await userEvent.type(input, '1a2');
    expect(input.value).toBe('12');
    await userEvent.clear(input);
    expect(screen.getByTestId('value')).toHaveTextContent('[]');
    expect(screen.getByTestId('issue')).toHaveTextContent('false|');
  });
});
