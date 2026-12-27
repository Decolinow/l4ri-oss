import { DatePicker, Input, Select, Space } from 'antd';
import type { RangePickerProps } from 'antd/es/date-picker';
import dayjs from 'dayjs';
import { ReactNode } from 'react';
import { antdLocaleFor } from '../theme/antdLocale';
import { getLanguage } from '../../app/preferences/userPreferences';
import { LariDensity } from '../theme/LariDensity';
import type { LariDensityValue } from '../theme/LariDensity';
import { t } from '../../i18n';

type DateRangeValue = RangePickerProps['value'];
type RangePresets = NonNullable<RangePickerProps['presets']>;

/** Shortcuts for the common reporting windows; each range ends today and includes it. */
export function lariDateRangePresets(): RangePresets {
  const lastDays = (days: number) => () => [dayjs().subtract(days - 1, 'day'), dayjs()] as [dayjs.Dayjs, dayjs.Dayjs];
  return [
    { label: t('Last 7 days'), value: lastDays(7) },
    { label: t('Last 30 days'), value: lastDays(30) },
    { label: t('Last 90 days'), value: lastDays(90) },
  ];
}

export interface LariFilterBarOption {
  label: string;
  value: string;
}

export interface LariFilterBarProps {
  search?: {
    value: string;
    onChange: (value: string) => void;
    placeholder?: string;
    ariaLabel?: string;
  };
  select?: {
    value?: string;
    onChange: (value: string) => void;
    options: LariFilterBarOption[];
    placeholder?: string;
    ariaLabel?: string;
  };
  dateRange?: {
    value?: DateRangeValue;
    onChange: (value: DateRangeValue) => void;
    placeholder?: [string, string];
    ariaLabel?: string;
    /** `true` adds the Last 7, 30 and 90 days shortcuts; pass a list to use your own. */
    presets?: boolean | RangePresets;
  };
  children?: ReactNode;
  className?: string;
  /** `compact` gives the filter controls 32 px for admin and table toolbars. Inherits the ambient density when omitted. */
  density?: LariDensityValue;
}

/** Composable toolbar for search, select, date-range, and screen-specific filters. */
export function LariFilterBar({
  search,
  select,
  dateRange,
  children,
  className,
  density,
}: LariFilterBarProps) {
  const bar = (
    <Space className={className} wrap size="middle">
      {search && (
        <Input.Search
          value={search.value}
          onChange={(event) => search.onChange(event.target.value)}
          placeholder={search.placeholder ?? t('Search')}
          aria-label={search.ariaLabel ?? search.placeholder ?? t('Search')}
          allowClear
        />
      )}
      {select && (
        <Select
          value={select.value || undefined}
          onChange={select.onChange}
          options={select.options}
          placeholder={select.placeholder ?? t('Filter')}
          aria-label={select.ariaLabel ?? select.placeholder ?? t('Filter')}
          allowClear
        />
      )}
      {dateRange && (
        <DatePicker.RangePicker
          value={dateRange.value as never}
          onChange={(value) => dateRange.onChange(value as DateRangeValue)}
          placeholder={dateRange.placeholder}
          locale={antdLocaleFor(getLanguage()).DatePicker}
          presets={dateRange.presets === true ? lariDateRangePresets() : dateRange.presets || undefined}
          aria-label={dateRange.ariaLabel ?? t('Date range')}
          allowClear
        />
      )}
      {children}
    </Space>
  );
  return density ? <LariDensity density={density}>{bar}</LariDensity> : bar;
}

export interface LariFilterRowProps {
  children: ReactNode;
  /** Buttons that belong to the whole row (refresh, settings); they sit at the end of the line. */
  actions?: ReactNode;
  className?: string;
}

/**
 * A row of labelled filters on one line. The fields keep their natural width, the row wraps as a unit, and the row's own
 * actions stay at the end instead of falling to a line of their own.
 */
export function LariFilterRow({ children, actions, className }: LariFilterRowProps) {
  return (
    <div className={['lari-filter-row', className].filter(Boolean).join(' ')}>
      <div className="lari-filter-row__fields">{children}</div>
      {actions ? <div className="lari-filter-row__actions">{actions}</div> : null}
    </div>
  );
}

export interface LariFilterFieldProps {
  label: ReactNode;
  children: ReactNode;
  className?: string;
}

/** One filter with its visible label above the control, so every filter of a screen is labelled the same way. */
export function LariFilterField({ label, children, className }: LariFilterFieldProps) {
  return (
    <label className={['lari-filter-field', className].filter(Boolean).join(' ')}>
      <span className="lari-filter-field__label">{label}</span>
      {children}
    </label>
  );
}
