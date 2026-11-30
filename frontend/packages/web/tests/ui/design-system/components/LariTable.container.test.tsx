import React from 'react';
import { act, render, screen } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { LariTable, LARI_TABLE_CARD_CONTAINER_MAX_WIDTH } from '../../../../dist/design-system/components/LariTable.js';
import { LariDataTable } from '../../../../dist/design-system/components/LariDataTable.js';

interface Row {
  id: string;
  model: string;
  requests: number;
  cost: string;
}

const rows: Row[] = [
  { id: '1', model: 'gpt-5.4', requests: 120, cost: '$4.20' },
  { id: '2', model: 'claude-sonnet', requests: 80, cost: '$2.10' },
];

const columns = [
  { title: 'Model', key: 'model', dataIndex: 'model' },
  { title: 'Requests', key: 'requests', dataIndex: 'requests' },
  { title: 'Cost', key: 'cost', dataIndex: 'cost' },
];

/** What jsdom cannot compute: the width of the container and of the table's scroll area. */
const layout = { hostWidth: 480, contentWidth: 900 };
const observers: Array<() => void> = [];

const originalMatchMedia = window.matchMedia;
const originalResizeObserver = globalThis.ResizeObserver;
const clientWidth = Object.getOwnPropertyDescriptor(HTMLElement.prototype, 'clientWidth');
const scrollWidth = Object.getOwnPropertyDescriptor(HTMLElement.prototype, 'scrollWidth');

function wideViewport() {
  window.matchMedia = vi.fn().mockImplementation((query: string) => {
    const min = /min-width:\s*(\d+)px/.exec(query);
    const max = /max-width:\s*(\d+)px/.exec(query);
    const matches = max ? 1280 <= Number(max[1]) : min ? 1280 >= Number(min[1]) : false;
    return { matches, media: query, onchange: null, addListener: vi.fn(), removeListener: vi.fn(), addEventListener: vi.fn(), removeEventListener: vi.fn(), dispatchEvent: vi.fn() };
  }) as unknown as typeof window.matchMedia;
}

function resizeContainer(width: number) {
  layout.hostWidth = width;
  act(() => { observers.forEach((callback) => callback()); });
}

beforeEach(() => {
  layout.hostWidth = 480;
  layout.contentWidth = 900;
  observers.length = 0;
  wideViewport();
  globalThis.ResizeObserver = class {
    constructor(callback: () => void) { observers.push(callback); }
    observe() {}
    unobserve() {}
    disconnect() {}
  } as unknown as typeof ResizeObserver;
  Object.defineProperty(HTMLElement.prototype, 'clientWidth', {
    configurable: true,
    get() { return this.classList.contains('lari-table-host') || this.classList.contains('ant-table-content') || this.classList.contains('ant-table-body') ? layout.hostWidth : 0; },
  });
  Object.defineProperty(HTMLElement.prototype, 'scrollWidth', {
    configurable: true,
    get() {
      if (this.classList.contains('ant-table-content') || this.classList.contains('ant-table-body')) return Math.max(layout.contentWidth, layout.hostWidth);
      return this.classList.contains('lari-table-host') ? layout.hostWidth : 0;
    },
  });
});

afterEach(() => {
  window.matchMedia = originalMatchMedia;
  globalThis.ResizeObserver = originalResizeObserver;
  if (clientWidth) Object.defineProperty(HTMLElement.prototype, 'clientWidth', clientWidth);
  if (scrollWidth) Object.defineProperty(HTMLElement.prototype, 'scrollWidth', scrollWidth);
});

const mode = (container: HTMLElement) => container.querySelector('.lari-table-host')?.getAttribute('data-table-mode');

describe('LariTable in a narrow container on a wide screen', () => {
  it('switches to stacked cards with every column visible when the table would scroll sideways', () => {
    const { container } = render(<LariTable<Row> rowKey="id" dataSource={rows} columns={columns} scroll={{ x: 'max-content' }} />);

    expect(mode(container)).toBe('cards');
    expect(container.querySelector('table')).toBeNull();
    const first = container.querySelectorAll('.lari-table-cards__card')[0] as HTMLElement;
    expect(first.textContent).toContain('gpt-5.4');
    expect(first.textContent).toContain('Requests');
    expect(first.textContent).toContain('$4.20');
  });

  it('stays a scrolling table in a narrow container when cardLayout is never (reporting tables)', () => {
    const { container } = render(<LariTable<Row> rowKey="id" dataSource={rows} columns={columns} scroll={{ x: 'max-content' }} cardLayout="never" />);

    expect(mode(container)).toBe('table');
    expect(container.querySelector('table')).not.toBeNull();
    expect(container.querySelector('.lari-table-cards')).toBeNull();
  });

  it('LariDataTable narrowLayout="scroll" keeps its table in a narrow container, the default still turns into cards', () => {
    const items = [{ id: '1', model: 'gpt-5.4' }];
    const cols = [{ header: 'Model', render: (row: { model: string }) => row.model }, { header: 'Cost', render: () => '$1.00' }];
    const scrolled = render(<LariDataTable items={items} getKey={(row) => row.id} columns={cols} narrowLayout="scroll" />);
    expect(mode(scrolled.container)).toBe('table');
    scrolled.unmount();
    const regular = render(<LariDataTable items={items} getKey={(row) => row.id} columns={cols} />);
    expect(mode(regular.container)).toBe('cards');
  });

  it('keeps the table when its columns fit the container', () => {
    layout.contentWidth = 400;

    const { container } = render(<LariTable<Row> rowKey="id" dataSource={rows} columns={columns} />);

    expect(mode(container)).toBe('table');
    expect(container.querySelector('table')).not.toBeNull();
  });

  it('keeps the scrolling table in a container that is not narrow', () => {
    layout.hostWidth = LARI_TABLE_CARD_CONTAINER_MAX_WIDTH + 80;

    const { container } = render(<LariTable<Row> rowKey="id" dataSource={rows} columns={columns} />);

    expect(mode(container)).toBe('table');
  });

  it('follows the container: cards while it is narrow, the table again once it is wide enough for the columns', () => {
    const { container } = render(<LariTable<Row> rowKey="id" dataSource={rows} columns={columns} />);
    expect(mode(container)).toBe('cards');

    resizeContainer(700);
    expect(mode(container)).toBe('cards');

    resizeContainer(940);
    expect(mode(container)).toBe('table');
    expect(container.querySelector('table')).not.toBeNull();
  });

  it('keeps a table with row selection, because cards have no selection column', () => {
    const { container } = render(<LariTable<Row> rowKey="id" dataSource={rows} columns={columns} rowSelection={{}} />);

    expect(mode(container)).toBe('table');
  });

  it('applies to LariDataTable, with its row actions inside the card', () => {
    const { container } = render(
      <LariDataTable
        items={rows}
        getKey={(row) => row.id}
        columns={[
          { header: 'Model', render: (row: Row) => row.model },
          { header: 'Cost', render: (row: Row) => row.cost },
        ]}
        onEdit={() => undefined}
        getRowLabel={(row) => row.model}
      />,
    );

    expect(mode(container)).toBe('cards');
    expect(screen.getByRole('button', { name: 'Edit gpt-5.4' })).toBeInTheDocument();
  });

  it('lets a selectable card be opened from the keyboard', () => {
    const onOpen = vi.fn();
    const { container } = render(
      <LariTable<Row>
        rowKey="id"
        dataSource={rows}
        columns={columns}
        onRow={(row) => ({
          onClick: () => onOpen(row.id),
          tabIndex: 0,
          onKeyDown: (event) => { if (event.key === 'Enter') onOpen(row.id); },
        })}
      />,
    );
    const card = container.querySelectorAll('.lari-table-cards__card')[1] as HTMLElement;

    expect(card.tabIndex).toBe(0);
    card.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true }));
    expect(onOpen).toHaveBeenCalledWith('2');
  });
});
