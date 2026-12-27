import React, { type ReactNode } from 'react';
import { Radio, Select } from 'antd';
import { LariFormField } from './LariForm';
import { useMediaQuery } from '../../hooks/useMediaQuery';

/** The labels that fit side by side on a phone; longer sets are picked from a list there instead of stacking buttons. */
const PHONE_SEGMENTED_CHARACTERS = 22;

export interface LariChoiceProps<T extends string> {
  label: string;
  hint?: ReactNode;
  value: T;
  options: readonly { value: T; label: string }[];
  onChange: (value: T) => void;
}

/** One choice among a few: a segmented group when the options fit in a row, otherwise a select. */
export function LariChoice<T extends string>({ label, hint, value, options, onChange }: LariChoiceProps<T>) {
  const phone = useMediaQuery('(max-width: 480px)');
  const asList = phone && options.reduce((total, option) => total + option.label.length, 0) > PHONE_SEGMENTED_CHARACTERS;
  const items = options.map((option) => ({ value: option.value, label: option.label }));
  return (
    <LariFormField label={label} hint={hint}>
      {asList
        ? <Select aria-label={label} value={value} options={items} onChange={(next) => onChange(next as T)} />
        : <Radio.Group aria-label={label} optionType="button" value={value} options={items} onChange={(event) => onChange(event.target.value as T)} />}
    </LariFormField>
  );
}
