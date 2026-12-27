import React from 'react';
import { Badge, Button, DatePicker, Select } from 'antd';
import { FilterOutlined } from '@ant-design/icons';
import dayjs from 'dayjs';
import { LariFormField, LariFormGrid, LariFormInput } from '../../design-system/components/LariForm';
import { LariMultiSelect } from '../../design-system/components/LariMultiSelect';
import { LariSettingToggle } from '../../design-system/components/LariSettingToggle';
import { LariStatusTag } from '../../design-system/components/LariStatusTag';
import { antdLocaleFor } from '../../design-system/theme/antdLocale';
import { getLanguage } from '../../app/preferences/userPreferences';
import {
  RUN_PERIOD_LABELS,
  RUN_STATES,
  RUN_STATE_LABELS,
  RUN_STATE_TONES,
  type RunHistoryFilters,
  type RunPeriod,
} from './runHistoryQuery';
import { t } from '../../i18n';

/** A choice of the Agent or User select. `deleted` ones are muted and carry "(deleted)". */
export interface RunFilterChoice {
  value: string;
  label: string;
  deleted?: boolean;
}

export interface RunModelChoice {
  value: string;
  label: string;
}

export const MODEL_VALUE_SEPARATOR = '\u001f';

export function modelFilterValue(filters: Pick<RunHistoryFilters, 'provider' | 'model'>): string {
  return filters.provider || filters.model ? `${filters.provider}${MODEL_VALUE_SEPARATOR}${filters.model}` : '';
}

/** The id of the "More filters" region, so the button can say which region it opens. */
export const RUN_MORE_FILTERS_ID = 'run-history-more-filters';

export interface RunHistoryFilterBarProps {
  filters: RunHistoryFilters;
  onChange: (patch: Partial<RunHistoryFilters>) => void;
  /** The text box content, which commits to `filters.q` after a pause or on Enter. */
  searchDraft: string;
  onSearchDraftChange: (text: string) => void;
  onSearchCommit: () => void;
  agents: RunFilterChoice[];
  /** Administrator view: the user select is shown. */
  users?: RunFilterChoice[];
  models: RunModelChoice[];
  onAgentSearch?: (text: string) => void;
  onUserSearch?: (text: string) => void;
  /**
   * `row` (a wide screen): search, agent, state and period in one row, and the rest behind "More filters". `stacked` (the phone
   * drawer): every filter in one grid, no disclosure.
   */
  layout?: 'row' | 'stacked';
  /** Whether the "More filters" region is open (row layout). */
  moreOpen?: boolean;
  onMoreOpenChange?: (open: boolean) => void;
  /** How many of the filters behind "More filters" are active; shown on its button. */
  moreActiveCount?: number;
}

function choiceOptions(choices: RunFilterChoice[]) {
  return choices.map((choice) => ({
    value: choice.value,
    searchText: `${choice.label} ${choice.deleted ? t('deleted') : ''}`.toLowerCase(),
    label: choice.deleted
      ? <span className="run-history-muted">{t('{name} (deleted)', { name: choice.label })}</span>
      : choice.label,
  }));
}

function filterBySearchText(input: string, option?: { searchText?: string }): boolean {
  const needle = input.trim().toLowerCase();
  return !needle || option?.searchText?.includes(needle) === true;
}

/**
 * The filters of the run history: every control is labelled, the values live in the parent (and in the URL), and the
 * same controls fill the page on a wide screen and the drawer on a phone. On a wide screen the four filters people use
 * (search, agent, state, period) are one row; user, model and the delegated-runs switch are behind "More filters".
 */
export function RunHistoryFilterBar({
  filters,
  onChange,
  searchDraft,
  onSearchDraftChange,
  onSearchCommit,
  agents,
  users,
  models,
  onAgentSearch,
  onUserSearch,
  layout = 'row',
  moreOpen = false,
  onMoreOpenChange,
  moreActiveCount = 0,
}: RunHistoryFilterBarProps) {
  const selectedAgent = filters.agentId || undefined;
  const agentOptions = choiceOptions(agents);
  const modelOptions = models.map((model) => ({ value: model.value, label: model.label, searchText: model.label.toLowerCase() }));
  const searchTextTooShort = searchDraft.trim().length === 1;
  const stacked = layout === 'stacked';

  const setPeriod = (period: RunPeriod) => {
    onChange(period === 'custom'
      ? { period, from: filters.from, to: filters.to }
      : { period, from: '', to: '' });
  };

  // The placeholder already says what the search matches, so the only hint is the one that appears when it matters.
  const searchField = (
    <LariFormField
      key="search"
      label={t('Search')}
      className="run-history-filter-row__search"
      hint={searchTextTooShort ? t('Type at least 2 characters.') : undefined}
    >
      <LariFormInput
        type="search"
        aria-label={t('Search runs')}
        placeholder={t('Search the first words of the message')}
        value={searchDraft}
        maxLength={100}
        allowClear
        onChange={(event) => onSearchDraftChange(event.target.value)}
      />
    </LariFormField>
  );

  const agentField = (
    <LariFormField key="agent" label={t('Agent')}>
      <Select
        aria-label={t('Agent')}
        className="lari-form-control lari-form-control--full-width"
        showSearch
        allowClear
        virtual={false}
        placeholder={t('All agents')}
        value={selectedAgent}
        options={agentOptions}
        filterOption={(input, option) => filterBySearchText(input, option as { searchText?: string })}
        onSearch={onAgentSearch}
        onChange={(next) => onChange({ agentId: typeof next === 'string' ? next : '', agentName: '' })}
      />
    </LariFormField>
  );

  const stateField = (
    <LariFormField key="state" label={t('State')}>
      <LariMultiSelect
        aria-label={t('State')}
        placeholder={t('Any state')}
        value={filters.states}
        onChange={(states) => onChange({ states })}
        options={RUN_STATES.map((state) => ({
          value: state,
          searchText: `${state} ${t(RUN_STATE_LABELS[state] ?? state)}`,
          label: <LariStatusTag status={state} labels={RUN_STATE_LABELS} toneMap={RUN_STATE_TONES} />,
        }))}
      />
    </LariFormField>
  );

  const periodField = (
    <LariFormField key="period" label={t('Period')}>
      <Select
        aria-label={t('Period')}
        className="lari-form-control lari-form-control--full-width"
        allowClear
        placeholder={t('Any time')}
        value={filters.period || undefined}
        options={(Object.keys(RUN_PERIOD_LABELS) as Exclude<RunPeriod, ''>[])
          .map((period) => ({ value: period, label: t(RUN_PERIOD_LABELS[period]) }))}
        onChange={(next) => setPeriod((next as RunPeriod | undefined) ?? '')}
      />
    </LariFormField>
  );

  const rangeField = filters.period === 'custom' ? (
    <LariFormField key="range" label={t('Custom range')} className="run-history-filter-row__range">
      <DatePicker.RangePicker
        aria-label={t('Custom range')}
        className="lari-form-control--full-width"
        locale={antdLocaleFor(getLanguage()).DatePicker}
        allowClear
        value={[filters.from ? dayjs(filters.from) : null, filters.to ? dayjs(filters.to) : null]}
        onChange={(range) => onChange({
          from: range?.[0] ? range[0].format('YYYY-MM-DD') : '',
          to: range?.[1] ? range[1].format('YYYY-MM-DD') : '',
        })}
      />
    </LariFormField>
  ) : null;

  const userField = users ? (
    <LariFormField key="user" label={t('User')}>
      <Select
        aria-label={t('User')}
        className="lari-form-control lari-form-control--full-width"
        showSearch
        allowClear
        virtual={false}
        placeholder={t('All users')}
        value={filters.userId || undefined}
        options={choiceOptions(users)}
        filterOption={(input, option) => filterBySearchText(input, option as { searchText?: string })}
        onSearch={onUserSearch}
        onChange={(next) => onChange({ userId: typeof next === 'string' ? next : '' })}
      />
    </LariFormField>
  ) : null;

  const modelField = (
    <LariFormField key="model" label={t('Provider and model')}>
      <Select
        aria-label={t('Provider and model')}
        className="lari-form-control lari-form-control--full-width"
        showSearch
        allowClear
        virtual={false}
        placeholder={t('Any model')}
        value={modelFilterValue(filters) || undefined}
        options={modelOptions}
        filterOption={(input, option) => filterBySearchText(input, option as { searchText?: string })}
        onChange={(next) => {
          const value = typeof next === 'string' ? next : '';
          const [provider = '', model = ''] = value.split(MODEL_VALUE_SEPARATOR);
          onChange({ provider, model });
        }}
      />
    </LariFormField>
  );

  // The switch is named by its own text: no field label above it repeats the name.
  const delegatedToggle = (
    <LariSettingToggle
      title={t('Hide delegated runs')}
      description={t('Show only the runs people started, not the ones an agent handed to another agent.')}
      checked={filters.hideDelegated}
      onChange={(hideDelegated) => onChange({ hideDelegated })}
    />
  );

  return (
    <form
      className="run-history-filters"
      role="search"
      aria-label={t('Run filters')}
      onSubmit={(event) => { event.preventDefault(); onSearchCommit(); }}
    >
      {stacked ? (
        <>
          <LariFormGrid columns="auto">
            {searchField}
            {agentField}
            {userField}
            {stateField}
            {periodField}
            {rangeField}
            {modelField}
          </LariFormGrid>
          <div className="run-history-more__toggle">{delegatedToggle}</div>
        </>
      ) : (
        <>
          <LariFormGrid columns="auto" className="run-history-filter-row">
            {searchField}
            {agentField}
            {stateField}
            {periodField}
            {rangeField}
            <div className="run-history-filter-row__more">
              <Badge count={moreOpen ? 0 : moreActiveCount} size="small">
                <Button
                  icon={<FilterOutlined aria-hidden />}
                  aria-expanded={moreOpen}
                  aria-controls={RUN_MORE_FILTERS_ID}
                  onClick={() => onMoreOpenChange?.(!moreOpen)}
                >
                  {t('More filters')}
                </Button>
              </Badge>
            </div>
          </LariFormGrid>
          {moreOpen ? (
            <div id={RUN_MORE_FILTERS_ID} role="group" aria-label={t('More filters')} className="run-history-more">
              <LariFormGrid columns="auto">
                {userField}
                {modelField}
              </LariFormGrid>
              <div className="run-history-more__toggle">{delegatedToggle}</div>
            </div>
          ) : null}
        </>
      )}
    </form>
  );
}
