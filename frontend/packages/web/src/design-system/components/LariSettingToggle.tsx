import { useId } from 'react';
import { Switch, Typography } from 'antd';

export interface LariSettingToggleProps {
  title: string;
  description: string;
  checked: boolean;
  disabled?: boolean;
  onChange: (checked: boolean) => void;
}

/**
 * Wraps antd Switch for an on/off setting with a title and an explanation.
 * The switch sits directly before its text (never at the far edge of a wide row), so the control and the
 * words that name it are read together. The switch is named by the title and described by the explanation,
 * and clicking the title toggles it, so a column of toggles stays distinguishable to a screen reader.
 * onChange's extra event arg is dropped to keep the `(checked: boolean) => void` signature.
 */
export function LariSettingToggle({ title, description, checked, disabled, onChange }: LariSettingToggleProps) {
  const uid = useId().replace(/:/g, '');
  const switchId = `lari-setting-${uid}`;
  const titleId = `${switchId}-title`;
  const descriptionId = `${switchId}-description`;
  return (
    <div className="lari-setting-toggle">
      <Switch
        id={switchId}
        aria-labelledby={titleId}
        aria-describedby={descriptionId}
        checked={checked}
        disabled={disabled}
        onChange={(nextChecked) => onChange(nextChecked)}
      />
      <div className="lari-setting-toggle__text">
        <label htmlFor={switchId} id={titleId} className="lari-setting-toggle__title">{title}</label>
        <Typography.Text type="secondary" id={descriptionId} className="lari-setting-toggle__description">{description}</Typography.Text>
      </div>
    </div>
  );
}
