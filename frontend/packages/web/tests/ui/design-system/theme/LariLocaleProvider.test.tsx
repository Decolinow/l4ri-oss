import React from 'react';
import { render, screen } from '@testing-library/react';
import { DatePicker, Empty } from 'antd';
import { describe, expect, test } from 'vitest';
import { LariLocaleProvider, useLariLocale } from '../../../../dist/design-system/theme/LariLocaleProvider.js';
import { antdLocaleFor } from '../../../../dist/design-system/theme/antdLocale.js';

function Probe() {
  const { locale, currency, timeZone } = useLariLocale();
  return <span data-testid="probe">{`${locale}|${currency ?? 'none'}|${timeZone}`}</span>;
}

describe('useLariLocale', () => {
  test('defaults to en-US, no currency and UTC without a provider', () => {
    render(<Probe />);
    expect(screen.getByTestId('probe')).toHaveTextContent('en-US|none|UTC');
  });

  test('exposes the configured locale, currency and time zone', () => {
    render(
      <LariLocaleProvider locale="pt-BR" currency="brl" timeZone="America/Sao_Paulo">
        <Probe />
      </LariLocaleProvider>,
    );
    expect(screen.getByTestId('probe')).toHaveTextContent('pt-BR|BRL|America/Sao_Paulo');
  });

  test('falls back to the defaults for missing, blank or invalid values', () => {
    render(
      <LariLocaleProvider locale="not a locale!" currency="dollars" timeZone="Mars/Olympus">
        <Probe />
      </LariLocaleProvider>,
    );
    expect(screen.getByTestId('probe')).toHaveTextContent('en-US|none|UTC');
  });

  test('treats null and blank values as unset', () => {
    render(
      <LariLocaleProvider locale={null} currency={null} timeZone="  ">
        <Probe />
      </LariLocaleProvider>,
    );
    expect(screen.getByTestId('probe')).toHaveTextContent('en-US|none|UTC');
  });
});

describe('antd locale', () => {
  test('pins the antd pack to English', () => {
    expect(antdLocaleFor('en-US').locale).toBe('en');
  });

  test('built-in antd texts stay English under a Portuguese tenant', () => {
    render(
      <LariLocaleProvider locale="pt-BR">
        <Empty />
        <DatePicker />
      </LariLocaleProvider>,
    );
    expect(document.querySelector('.ant-empty-description')).toHaveTextContent('No data');
    expect(screen.getByPlaceholderText('Select date')).toBeInTheDocument();
  });

  test('keeps English texts for en-US', () => {
    render(
      <LariLocaleProvider locale="en-US">
        <Empty />
      </LariLocaleProvider>,
    );
    expect(document.querySelector('.ant-empty-description')).toHaveTextContent('No data');
  });
});
