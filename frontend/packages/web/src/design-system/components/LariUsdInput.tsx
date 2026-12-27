import React from 'react';
import { Tooltip } from 'antd';
import type { InputNumberProps } from 'antd';
import { LariNumberInput } from './LariNumberInput';
import { useUsdMoney } from '../../hooks/useUsdMoney';

export interface LariUsdInputProps extends Omit<InputNumberProps<number>, 'value' | 'onChange' | 'min' | 'max' | 'prefix'> {
  /** The amount in US dollars, as it is stored. */
  value: number | null | undefined;
  /** Receives US dollars, or null when the field is cleared. */
  onChange: (dollars: number | null) => void;
  /** Bounds in US dollars. */
  min?: number;
  max?: number;
}

/**
 * A field for an amount of AI spend: with an exchange rate it shows and takes reais, and the tooltip says the dollars; without one it
 * takes dollars. The value in and out is always in dollars.
 */
export function LariUsdInput({ value, onChange, min, max, ...props }: LariUsdInputProps) {
  const money = useUsdMoney();
  return (
    <Tooltip title={money.dollars(value)}>
      <LariNumberInput<number>
        {...props}
        prefix={money.symbol}
        value={money.shown(value)}
        min={money.shown(min) ?? undefined}
        max={money.shown(max) ?? undefined}
        onChange={(typed) => onChange(money.toDollars(typed))}
      />
    </Tooltip>
  );
}
