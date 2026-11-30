import { describe, expect, it, vi } from 'vitest';
import { render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { theme as antdTheme } from 'antd';
import dayjs from 'dayjs';
import { LariFilterBar, lariDateRangePresets } from '../../../../dist/design-system/components/LariFilterBar.js';
import { LariLocaleProvider } from '../../../../dist/design-system/theme/LariLocaleProvider.js';

describe('LariFilterBar date range', () => {
  it('offers last 7, 30 and 90 day presets that include today', () => {
    const today = dayjs();
    const presets = lariDateRangePresets();

    expect(presets.map((preset) => preset.label)).toEqual(['Last 7 days', 'Last 30 days', 'Last 90 days']);
    const [start, end] = (presets[1].value as () => [dayjs.Dayjs, dayjs.Dayjs])();
    expect(end.format('YYYY-MM-DD')).toBe(today.format('YYYY-MM-DD'));
    expect(end.diff(start, 'day')).toBe(29);
  });

  it('applies a preset through onChange as soon as it is picked', async () => {
    const onChange = vi.fn();
    const { container } = render(<LariFilterBar dateRange={{ onChange, presets: true }} />);

    await userEvent.click(container.querySelector('.ant-picker-input input') as HTMLInputElement);
    await userEvent.click(await screen.findByText('Last 7 days'));

    expect(onChange).toHaveBeenCalledTimes(1);
    const [start, end] = onChange.mock.calls[0][0];
    expect(end.diff(start, 'day')).toBe(6);
  });

  it('shows no presets unless asked', async () => {
    const { container } = render(<LariFilterBar dateRange={{ onChange: vi.fn() }} />);

    await userEvent.click(container.querySelector('.ant-picker-input input') as HTMLInputElement);
    await waitFor(() => expect(document.querySelector('.ant-picker-dropdown')).not.toBeNull());
    expect(screen.queryByText('Last 7 days')).toBeNull();
  });

  it('keeps the picker texts in English under a Portuguese tenant', () => {
    const { container } = render(
      <LariLocaleProvider locale="pt-BR">
        <LariFilterBar dateRange={{ onChange: vi.fn() }} />
      </LariLocaleProvider>,
    );

    const placeholders = Array.from(container.querySelectorAll('.ant-picker-input input')).map((input) => input.getAttribute('placeholder'));
    expect(placeholders).toEqual(['Start date', 'End date']);
  });

  it('switches its controls to compact when asked', () => {
    function Probe() {
      return <output data-testid="h">{antdTheme.useToken().token.controlHeight}</output>;
    }
    render(<LariFilterBar density="compact"><Probe /></LariFilterBar>);

    expect(screen.getByTestId('h').textContent).toBe('32');
  });
});
