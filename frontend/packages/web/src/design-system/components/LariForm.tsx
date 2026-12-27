import React, { ReactNode, isValidElement } from 'react';
import { Button, Checkbox, Form, Input, Radio, Select, Switch, Tooltip, Typography } from 'antd';
import type { InputNumberProps } from 'antd/es/input-number';
import type { InputProps } from 'antd/es/input';
import type { TextAreaProps } from 'antd/es/input/TextArea';
import type { SelectProps } from 'antd/es/select';
import { InfoCircleOutlined } from '@ant-design/icons';
import { LariHeadingLevelContext, nextHeadingLevel } from './LariSectionTitle';
import type { LariHeadingLevel } from './LariSectionTitle';
import { t } from '../../i18n';
import { LariNumberInput } from './LariNumberInput';

/**
 * Thin antd-backed replacements for components/ui/FormControls.tsx,
 * preserving native-DOM-event call-site shapes ("onChange={(event) =>
 * setX(event.target.value)}") so the ~90 existing call sites keep working
 * unmodified. FormControls.tsx becomes a re-export shim over these.
 */

export type LariFormInputProps = Omit<InputProps, 'style'>;

/** Every shared single-line control carries `lari-form-control` (one height: the density's control height) and the full-width class. */
const CONTROL_CLASS = 'lari-form-control lari-form-control--full-width';

export function LariFormInput(props: LariFormInputProps) {
  const { className, ...antdProps } = props;
  return <Input {...antdProps} className={[CONTROL_CLASS, className].filter(Boolean).join(' ')} />;
}

export type LariFormNumberProps = Omit<InputNumberProps<number>, 'style'>;

/**
 * Numeric input at the same height and width as the other form controls.
 * `onChange` passes antd's value (`number | null`), not a DOM event.
 */
export function LariFormNumber(props: LariFormNumberProps) {
  const { className, ...antdProps } = props;
  return <LariNumberInput<number> {...antdProps} className={[CONTROL_CLASS, className].filter(Boolean).join(' ')} />;
}

export type LariFormTextareaProps = Omit<TextAreaProps, 'style'>;

export function LariFormTextarea(props: LariFormTextareaProps) {
  const { className, ...antdProps } = props;
  return <Input.TextArea {...antdProps} className={['lari-form-control--full-width', className].filter(Boolean).join(' ')} />;
}

export interface LariFormCheckboxProps {
  checked?: boolean;
  disabled?: boolean;
  onChange?: (event: { target: { checked: boolean } }) => void;
  className?: string;
  id?: string;
  name?: string;
  'aria-label'?: string;
  /** Visible label. Clicking it toggles the control, so no wrapping `<label>` is needed. */
  children?: ReactNode;
  /** Alias of `children`. */
  label?: ReactNode;
}

export function LariFormCheckbox({ onChange, label, children, ...props }: LariFormCheckboxProps) {
  const { className, ...antdProps } = props;
  return (
    <Checkbox
      {...antdProps}
      className={className}
      onChange={onChange ? (e) => onChange({ target: { checked: e.target.checked } }) : undefined}
    >
      {children ?? label}
    </Checkbox>
  );
}

export interface LariFormRadioProps {
  checked?: boolean;
  disabled?: boolean;
  name?: string;
  value?: string | number;
  onChange?: (event: { target: { checked: boolean } }) => void;
  className?: string;
  id?: string;
  'aria-label'?: string;
  /** Visible label. Clicking it selects the option. */
  children?: ReactNode;
  /** Alias of `children`. */
  label?: ReactNode;
}

export function LariFormRadio({ onChange, label, children, ...props }: LariFormRadioProps) {
  const { className, ...antdProps } = props;
  return (
    <Radio
      {...antdProps}
      className={className}
      onChange={onChange ? (e) => onChange({ target: { checked: e.target.checked } }) : undefined}
    >
      {children ?? label}
    </Radio>
  );
}

export function InfoTooltip({ text }: { text: string }) {
  return (
    <Tooltip title={text}>
      <Button type="text" size="small" icon={<InfoCircleOutlined aria-hidden />} aria-label={t('More information: {text}', { text })} />
    </Tooltip>
  );
}

export interface LariFormFieldProps {
  label: ReactNode;
  hint?: ReactNode;
  /** Validation message. Shown under the control, marks it invalid and is announced with it. */
  error?: ReactNode;
  /** Adds the required mark to the label and `aria-required` to the control. */
  required?: boolean;
  /** Label placement. Forms use `vertical` (label above the control). */
  layout?: 'vertical' | 'horizontal';
  /** Number of grid columns to span when placed inside a `LariFormGrid`. */
  span?: 2 | 3 | 4;
  htmlFor?: string;
  className?: string;
  children: ReactNode;
}

const joinIds = (...ids: (string | undefined | false)[]) => ids.filter(Boolean).join(' ') || undefined;

export function LariFormField({
  label,
  hint,
  error,
  required,
  layout = 'vertical',
  span,
  htmlFor,
  className,
  children,
}: LariFormFieldProps) {
  const uid = React.useId().replace(/:/g, '');
  const generatedId = `lari-field-${uid}`;
  const resolvedHtmlFor = htmlFor ?? generatedId;
  const hintId = hint ? `${resolvedHtmlFor}-hint` : undefined;
  const errorId = error ? `${resolvedHtmlFor}-error` : undefined;
  const onlyChild = React.Children.count(children) === 1
    ? React.Children.toArray(children)[0]
    : null;
  type ControlProps = { id?: string; 'aria-describedby'?: string };
  let content = children;
  if (React.isValidElement<ControlProps>(onlyChild)) {
    const wiring: Record<string, unknown> = {};
    if (!onlyChild.props.id) wiring.id = resolvedHtmlFor;
    const describedBy = joinIds(onlyChild.props['aria-describedby'], errorId, hintId);
    if (describedBy) wiring['aria-describedby'] = describedBy;
    if (error) wiring['aria-invalid'] = true;
    if (required) wiring['aria-required'] = true;
    // antd controls take a status; a plain DOM element would reject it.
    if (error && typeof onlyChild.type !== 'string') wiring.status = 'error';
    content = React.cloneElement(onlyChild, wiring);
  }
  const classes = ['lari-form-field', span ? `lari-form-field--span-${span}` : '', className]
    .filter(Boolean).join(' ');

  return (
    <Form.Item
      className={classes}
      label={label}
      htmlFor={resolvedHtmlFor}
      required={required}
      validateStatus={error ? 'error' : undefined}
      help={error ? <span id={errorId} role="alert">{error}</span> : hint ? <span id={hintId}>{hint}</span> : undefined}
      extra={error && hint ? <span id={hintId}>{hint}</span> : undefined}
      colon={false}
      layout={layout}
    >
      {content}
    </Form.Item>
  );
}

export interface LariFormGridProps {
  /**
   * Fixed column count on a wide container (4 and 3 fall to 2 columns on tablets, every count to 1 on a phone), or
   * `auto`: as many columns of at least 13 rem as fit the container (a dialog gets 2 or 3, a phone 1), with a span
   * meaning a full row.
   */
  columns?: 1 | 2 | 3 | 4 | 'auto';
  className?: string;
  children: ReactNode;
}

/** Lays fields out in equal, top-aligned columns; narrows to 2 columns on tablets and 1 below 576 px. */
export function LariFormGrid({ columns = 2, className, children }: LariFormGridProps) {
  return (
    <div
      className={['lari-form-grid', `lari-form-grid--columns-${columns}`, className].filter(Boolean).join(' ')}
    >
      {children}
    </div>
  );
}

export interface LariFormSectionProps {
  title: ReactNode;
  description?: ReactNode;
  /** `card` frames the group with the shared panel padding, border and surface; `plain` (default) is unframed. */
  variant?: 'plain' | 'card';
  /** Heading level of the title; the size stays the same. Defaults to the level of the surrounding page, card or group. */
  headingLevel?: LariHeadingLevel;
  className?: string;
  children: ReactNode;
}

/** A titled group of fields with an optional explanation. */
export function LariFormSection({ title, description, variant = 'plain', headingLevel, className, children }: LariFormSectionProps) {
  const contextLevel = React.useContext(LariHeadingLevelContext);
  const level = headingLevel ?? contextLevel;
  const uid = React.useId().replace(/:/g, '');
  const titleId = `lari-section-${uid}`;
  return (
    <section
      className={['lari-form-section', variant === 'card' ? 'lari-form-section--card' : '', className].filter(Boolean).join(' ')}
      aria-labelledby={titleId}
    >
      <header className="lari-form-section__header">
        <Typography.Title level={level} id={titleId} className="lari-form-section__title">{title}</Typography.Title>
        {description ? <Typography.Text type="secondary">{description}</Typography.Text> : null}
      </header>
      <LariHeadingLevelContext.Provider value={nextHeadingLevel(level)}>{children}</LariHeadingLevelContext.Provider>
    </section>
  );
}

export interface LariFormFooterProps {
  /** Renders a Cancel button to the left of the primary action. */
  onCancel?: () => void;
  cancelLabel?: string;
  /** Disables Cancel, for example while the primary action is in flight. */
  cancelDisabled?: boolean;
  /** Secondary controls on the left edge, such as an "active" switch or a reset action. */
  start?: ReactNode;
  /** Destructive action, kept on the left edge away from the primary one. */
  danger?: ReactNode;
  /** Pins the footer to the bottom of the scrolling container. */
  sticky?: boolean;
  /** Why the primary action is unavailable (for example `describeMissingFields` output). Shown beside the buttons while set. */
  blockedReason?: ReactNode;
  className?: string;
  /** The primary (and any secondary) actions, rendered after Cancel. */
  children?: ReactNode;
}

/**
 * Names the required fields that are still empty, for `LariFormFooter.blockedReason`.
 * Pass `false` (or anything falsy) for a field that is filled in; returns `undefined` when nothing is missing.
 */
export function describeMissingFields(missing: ReadonlyArray<string | false | null | undefined>): string | undefined {
  const names = missing.filter((name): name is string => Boolean(name));
  return names.length > 0 ? t('Required: {names}', { names: names.join(', ') }) : undefined;
}

/**
 * Consistent action row: the start slot (danger action, switch) on the left; the blocked reason, Cancel and the
 * primary action on the right. Below 576 px the reason moves above the buttons and the buttons stay right aligned.
 */
export function LariFormFooter({
  onCancel,
  cancelLabel = t('Cancel'),
  cancelDisabled,
  start,
  danger,
  sticky,
  blockedReason,
  className,
  children,
}: LariFormFooterProps) {
  const classes = ['lari-form-footer', sticky ? 'lari-form-footer--sticky' : '', className].filter(Boolean).join(' ');
  return (
    <div className={classes}>
      {start || danger ? (
        <div className="lari-form-footer__start">
          {danger}
          {start}
        </div>
      ) : null}
      {blockedReason ? <Typography.Text type="secondary" className="lari-form-footer__reason">{blockedReason}</Typography.Text> : null}
      <div className="lari-form-footer__actions">
        {onCancel ? <Button onClick={onCancel} disabled={cancelDisabled}>{cancelLabel}</Button> : null}
        {children}
      </div>
    </div>
  );
}

export interface LariFormToggleFieldProps {
  /** The field label, on the same label row as every other field. */
  label: ReactNode;
  /** The text beside the control. Clicking it toggles the control. */
  optionLabel: ReactNode;
  checked: boolean;
  onChange?: (checked: boolean) => void;
  control?: 'checkbox' | 'switch';
  disabled?: boolean;
  hint?: ReactNode;
  /** Number of grid columns to span when placed inside a `LariFormGrid`. */
  span?: 2 | 3 | 4;
  className?: string;
}

/**
 * A checkbox or switch laid out like every other field: label above, the control in a box of the same height as an
 * input, an optional hint below. Use it in a `LariFormGrid` next to inputs and selects so the row stays aligned.
 */
export function LariFormToggleField({
  label,
  optionLabel,
  checked,
  onChange,
  control = 'checkbox',
  disabled,
  hint,
  span,
  className,
}: LariFormToggleFieldProps) {
  const uid = React.useId().replace(/:/g, '');
  const controlId = `lari-toggle-${uid}`;
  const labelId = `${controlId}-label`;
  const hintId = hint ? `${controlId}-hint` : undefined;
  const classes = ['lari-form-field', 'lari-form-field--toggle', span ? `lari-form-field--span-${span}` : '', className]
    .filter(Boolean).join(' ');
  return (
    <Form.Item
      className={classes}
      label={<span id={labelId}>{label}</span>}
      colon={false}
      layout="vertical"
      help={hint ? <span id={hintId}>{hint}</span> : undefined}
    >
      <div className="lari-form-toggle" role="group" aria-labelledby={labelId}>
        {control === 'switch' ? (
          <>
            <Switch
              id={controlId}
              checked={checked}
              disabled={disabled}
              aria-describedby={hintId}
              onChange={(next) => onChange?.(next)}
            />
            <label htmlFor={controlId}>{optionLabel}</label>
          </>
        ) : (
          <Checkbox
            id={controlId}
            checked={checked}
            disabled={disabled}
            aria-describedby={hintId}
            onChange={(event) => onChange?.(event.target.checked)}
          >
            {optionLabel}
          </Checkbox>
        )}
      </div>
    </Form.Item>
  );
}

/**
 * FormSelect's original contract is a native `<select>` taking `<option>`
 * JSX children (not antd's `options` array), used directly by ~15 call
 * sites. Rather than force a one-shot migration of every call site to
 * `options=[...]`, this adapts `<option>` children into antd Select options
 * internally, keeping both the children API and the native change-event
 * `onChange={(event) => ...event.target.value}` shape working.
 */
export interface LariFormSelectProps extends Omit<SelectProps, 'onChange' | 'options' | 'value' | 'style'> {
  children?: ReactNode;
  onChange?: (event: { target: { value: string } }) => void;
  /** Native <select> allows a number value (coerced to string by the DOM); mirrored here. */
  value?: string | number;
  /** Accepted for API compatibility with the native <select> this replaces; see LariEntitySelectProps.required. */
  required?: boolean;
}

function optionsFromChildren(children: ReactNode): { value: string | number; label: ReactNode; disabled?: boolean }[] {
  const options: { value: string | number; label: ReactNode; disabled?: boolean }[] = [];
  React.Children.forEach(children, (child) => {
    if (!isValidElement(child)) return;
    const childProps = child.props as { value?: string | number; children?: ReactNode; disabled?: boolean };
    const implicitValue = typeof childProps.children === 'string' || typeof childProps.children === 'number'
      ? childProps.children
      : '';
    options.push({
      value: childProps.value ?? implicitValue,
      label: childProps.children,
      disabled: childProps.disabled,
    });
  });
  return options;
}

export function LariFormSelect({
  children,
  onChange,
  value,
  required,
  className,
  placeholder,
  allowClear,
  ...props
}: LariFormSelectProps) {
  const childOptions = optionsFromChildren(children);
  const placeholderOption = childOptions.find((option) => String(option.value) === '');
  const options = childOptions.filter((option) => String(option.value) !== '');

  return (
    <Select
      {...props}
      className={[CONTROL_CLASS, className].filter(Boolean).join(' ')}
      virtual={false}
      aria-required={required}
      value={value === '' || value === undefined ? undefined : value}
      placeholder={placeholder ?? placeholderOption?.label}
      allowClear={allowClear ?? Boolean(placeholderOption)}
      options={options}
      onChange={onChange ? (nextValue) => onChange({ target: { value: String(nextValue ?? '') } }) : undefined}
    />
  );
}
