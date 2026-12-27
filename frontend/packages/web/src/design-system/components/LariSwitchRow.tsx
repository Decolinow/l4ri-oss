import React, { useId } from 'react';
import { Switch } from 'antd';
import './LariSwitchRow.css';

export interface LariSwitchRowProps {
  label: string;
  hint?: string;
  checked: boolean;
  disabled?: boolean;
  onChange: (checked: boolean) => void;
}

/** A preference that is on or off: its words on the left, the switch on the right, and the whole row toggles it. */
export function LariSwitchRow({ label, hint, checked, disabled, onChange }: LariSwitchRowProps) {
  const id = `lari-switch-${useId().replace(/:/g, '')}`;
  return (
    <label className="lari-switch-row" htmlFor={id}>
      <span className="lari-switch-row__text">
        <span id={`${id}-label`}>{label}</span>
        {hint && <span id={`${id}-hint`} className="lari-switch-row__hint">{hint}</span>}
      </span>
      <Switch
        id={id}
        aria-labelledby={`${id}-label`}
        aria-describedby={hint ? `${id}-hint` : undefined}
        checked={checked}
        disabled={disabled}
        onChange={(next) => onChange(next)}
      />
    </label>
  );
}
